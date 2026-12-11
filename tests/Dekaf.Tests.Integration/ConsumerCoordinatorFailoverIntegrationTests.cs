using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Producer;
using Microsoft.Extensions.Logging;
using TUnit.Logging.Microsoft;
using ConfluentKafka = Confluent.Kafka;

namespace Dekaf.Tests.Integration;

[Category("Consumer")]
[Category("Resilience")]
[NotInParallel("RackAwareKafkaContainer")]
[ClassDataSource<RackAwareKafkaContainer>(Shared = SharedType.PerTestSession)]
public sealed class ConsumerCoordinatorFailoverIntegrationTests(RackAwareKafkaContainer kafka)
{
    private const int ClassicDiagnosticCapacity = 4096;
    private readonly ConcurrentQueue<string> _classicDiagnostics = new();

    private const int PartitionCount = 6;
    private const int MessagesPerPartition = 20;
    private const int MessageCount = PartitionCount * MessagesPerPartition;
    private static readonly TimeSpan s_sessionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan s_coordinatorRecoveryTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Bound for a group to settle on a complete, non-overlapping assignment, and for consumers
    /// to drain the expected records. Every wait here polls a condition that a failed rebalance
    /// or a wedged consumer never satisfies; unbounded, such a wait burned the whole 240s test
    /// timeout and reported nothing but "timed out". Each bounded wait fails with the state it
    /// was stuck on instead, and three of them still fit inside the test timeout.
    /// </summary>
    private static readonly TimeSpan s_convergenceTimeout = TimeSpan.FromSeconds(60);

    [After(Test)]
    public void PrintClassicDiagnostics()
    {
        TestState? state = TestContext.Current?.Execution.Result?.State;
        if (state is not (TestState.Failed or TestState.Timeout or TestState.Cancelled)
            || _classicDiagnostics.IsEmpty)
        {
            return;
        }

        Console.WriteLine(string.Join(Environment.NewLine, _classicDiagnostics));
    }

    [Test]
    [Timeout(240_000)]
    public async Task CoordinatorFailover_CommitsResumeWithoutLossOrDuplicates(
        CancellationToken cancellationToken)
    {
        string groupId = $"coordinator-failover-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        int? stoppedBrokerId = null;
        using var scenarioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var records = new ConcurrentDictionary<(int Partition, long Offset), int>();

        await using IKafkaConsumer<string, string> first = await CreateConsumerAsync(groupId, listener: null, cancellationToken)
            .ConfigureAwait(false);
        await using IKafkaConsumer<string, string> second = await CreateConsumerAsync(groupId, listener: null, cancellationToken)
            .ConfigureAwait(false);
        first.Subscribe(topic);
        second.Subscribe(topic);
        Task[] consumeTasks = new[]
        {
            ConsumeAndCommitAsync(first, records, scenarioCancellation.Token),
            ConsumeAndCommitAsync(second, records, scenarioCancellation.Token)
        };

        try
        {
            await ProduceRangeAsync(topic, startPerPartition: 0, countPerPartition: 5, cancellationToken)
                .ConfigureAwait(false);
            await WaitForProgressOrFailureAsync(
                    records,
                    expectedCount: PartitionCount * 5,
                    consumeTasks,
                    cancellationToken)
                .ConfigureAwait(false);

            stoppedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(stoppedBrokerId.Value, expectedCoordinatorId);
            await kafka.StopBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            _ = await kafka.WaitForGroupCoordinatorChangeAsync(
                    groupId,
                    stoppedBrokerId.Value,
                    cancellationToken)
                .ConfigureAwait(false);

            await ProduceRangeAsync(topic, startPerPartition: 5, countPerPartition: 15, cancellationToken)
                .ConfigureAwait(false);
            await WaitForProgressOrFailureAsync(records, MessageCount, consumeTasks, cancellationToken)
                .ConfigureAwait(false);

            await kafka.StartBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            stoppedBrokerId = null;

            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(consumeTasks).ConfigureAwait(false);
            AssertCompleteSequences(records);
            await AssertCommittedOffsetsAsync(topic, groupId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(consumeTasks).ConfigureAwait(false);
            if (stoppedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    [Test]
    [Timeout(240_000)]
    public async Task CoordinatorFailover_HeartbeatsRediscoverAndConverge(
        CancellationToken cancellationToken)
    {
        string groupId = $"coordinator-heartbeat-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        var firstListener = new AssignmentListener();
        var secondListener = new AssignmentListener();
        int? stoppedBrokerId = null;
        using var scenarioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await using IKafkaConsumer<string, string> first = await CreateConsumerAsync(groupId, firstListener, cancellationToken)
            .ConfigureAwait(false);
        await using IKafkaConsumer<string, string> second = await CreateConsumerAsync(groupId, secondListener, cancellationToken)
            .ConfigureAwait(false);
        first.Subscribe(topic);
        second.Subscribe(topic);
        Task[] pollTasks = new[]
        {
            PollAsync(first, scenarioCancellation.Token),
            PollAsync(second, scenarioCancellation.Token)
        };

        try
        {
            await WaitForStableAssignmentAsync(firstListener, secondListener, pollTasks, cancellationToken)
                .ConfigureAwait(false);
            int revocationsBefore = firstListener.RevocationCount + secondListener.RevocationCount;
            stoppedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(stoppedBrokerId.Value, expectedCoordinatorId);

            await kafka.StopBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            _ = await kafka.WaitForGroupCoordinatorChangeAsync(
                    groupId,
                    stoppedBrokerId.Value,
                    cancellationToken)
                .ConfigureAwait(false);
            await AssertMembersSurviveCoordinatorMoveAsync(groupId, pollTasks, cancellationToken)
                .ConfigureAwait(false);
            await WaitForStableAssignmentAsync(firstListener, secondListener, pollTasks, cancellationToken)
                .ConfigureAwait(false);

            int revocationsAfter = firstListener.RevocationCount + secondListener.RevocationCount;
            AssertNoRebalanceStorm(revocationsBefore, revocationsAfter);

            await kafka.StartBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            stoppedBrokerId = null;
        }
        finally
        {
            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(pollTasks).ConfigureAwait(false);
            if (stoppedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    [Test]
    [Timeout(240_000)]
    public async Task CoordinatorFailover_DuringMemberJoin_Converges(
        CancellationToken cancellationToken)
    {
        string groupId = $"coordinator-join-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        var firstListener = new AssignmentListener();
        var secondListener = new AssignmentListener();
        int? stoppedBrokerId = null;
        using var scenarioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await using IKafkaConsumer<string, string> first = await CreateConsumerAsync(groupId, firstListener, cancellationToken)
            .ConfigureAwait(false);
        first.Subscribe(topic);
        Task firstPoll = PollAsync(first, scenarioCancellation.Token);
        Task? secondPoll = null;
        IKafkaConsumer<string, string>? second = null;

        try
        {
            await WaitForAssignmentCountAsync(firstListener, PartitionCount, [firstPoll], cancellationToken)
                .ConfigureAwait(false);
            stoppedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(stoppedBrokerId.Value, expectedCoordinatorId);
            await kafka.StopBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);

            second = await CreateConsumerAsync(groupId, secondListener, cancellationToken)
                .ConfigureAwait(false);
            second.Subscribe(topic);
            secondPoll = PollAsync(second, scenarioCancellation.Token);
            _ = await kafka.WaitForGroupCoordinatorChangeAsync(
                    groupId,
                    stoppedBrokerId.Value,
                    cancellationToken)
                .ConfigureAwait(false);
            await WaitForStableAssignmentAsync(
                    firstListener,
                    secondListener,
                    [firstPoll, secondPoll],
                    cancellationToken)
                .ConfigureAwait(false);

            TopicPartition[] overlap = firstListener.Assignment.Intersect(secondListener.Assignment).ToArray();
            await Assert.That(overlap).IsEmpty();

            await kafka.StartBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            stoppedBrokerId = null;
        }
        finally
        {
            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(secondPoll is null ? [firstPoll] : [firstPoll, secondPoll])
                .ConfigureAwait(false);
            if (second is not null)
            {
                await second.DisposeAsync().ConfigureAwait(false);
            }

            if (stoppedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Regression test for #3339. A crashed coordinator (SIGKILL, no controlled shutdown) keeps
    /// its identity in cluster metadata until its broker session times out, so FindCoordinator
    /// on a healthy broker keeps naming a broker that refuses every connection. The consumer's
    /// join path must retry through that window instead of surfacing the transport failure to
    /// the poll, and must resume consuming once the group moves.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task CoordinatorCrash_JoinRetriesThroughStaleMetadataAndResumesConsuming(
        CancellationToken cancellationToken)
    {
        string groupId = $"coordinator-crash-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        int? crashedBrokerId = null;
        using var scenarioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var records = new ConcurrentDictionary<(int Partition, long Offset), int>();

        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(groupId, listener: null, cancellationToken)
            .ConfigureAwait(false);
        consumer.Subscribe(topic);
        Task[] consumeTasks = new[] { ConsumeAsync(consumer, records, scenarioCancellation.Token) };

        try
        {
            await ProduceRangeAsync(topic, startPerPartition: 0, countPerPartition: 5, cancellationToken)
                .ConfigureAwait(false);
            await WaitForProgressOrFailureAsync(
                    records,
                    expectedCount: PartitionCount * 5,
                    consumeTasks,
                    cancellationToken)
                .ConfigureAwait(false);

            crashedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(crashedBrokerId.Value, expectedCoordinatorId);
            await kafka.KillBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            _ = await kafka.WaitForGroupCoordinatorChangeAsync(
                    groupId,
                    crashedBrokerId.Value,
                    cancellationToken)
                .ConfigureAwait(false);
            await AssertMembersSurviveCoordinatorMoveAsync(
                    groupId,
                    consumeTasks,
                    cancellationToken,
                    expectedMemberCount: 1)
                .ConfigureAwait(false);

            await ProduceRangeAsync(topic, startPerPartition: 5, countPerPartition: 15, cancellationToken)
                .ConfigureAwait(false);
            await WaitForProgressOrFailureAsync(records, MessageCount, consumeTasks, cancellationToken)
                .ConfigureAwait(false);

            await kafka.StartBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            crashedBrokerId = null;

            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(consumeTasks).ConfigureAwait(false);
            AssertNoRecordLoss(records);
        }
        finally
        {
            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(consumeTasks).ConfigureAwait(false);
            if (crashedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// An application commits right after its group coordinator is SIGKILLed. Cluster metadata
    /// keeps naming the dead broker for several seconds, so every coordinator lookup on a healthy
    /// broker returns a coordinator that refuses connections. The commit must retry through that
    /// window for its API timeout instead of failing after three quick attempts with a raw
    /// <see cref="System.Net.Sockets.SocketException"/>.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task CoordinatorCrash_CommitAsyncInsideStaleMetadataWindow_Succeeds(
        CancellationToken cancellationToken)
    {
        string groupId = $"coordinator-crash-commit-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        int? crashedBrokerId = null;

        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(groupId, listener: null, cancellationToken)
            .ConfigureAwait(false);
        consumer.Subscribe(topic);

        try
        {
            await ProduceRangeAsync(topic, startPerPartition: 0, MessagesPerPartition, cancellationToken)
                .ConfigureAwait(false);
            var nextOffsets = new Dictionary<int, long>();
            using (var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                drain.CancelAfter(s_convergenceTimeout);
                int consumed = 0;
                while (consumed < MessageCount)
                {
                    ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(2), drain.Token)
                        .ConfigureAwait(false);
                    if (result is not { } record)
                    {
                        continue;
                    }

                    nextOffsets[record.Partition] = record.Offset + 1;
                    consumed++;
                }
            }

            crashedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(crashedBrokerId.Value, expectedCoordinatorId);
            await kafka.KillBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);

            // No wait for the coordinator to move: the commit starts inside the window.
            await consumer.CommitAsync(
                    nextOffsets.Select(pair => new TopicPartitionOffset(topic, pair.Key, pair.Value)).ToArray(),
                    cancellationToken)
                .ConfigureAwait(false);

            await AssertCommittedOffsetsAsync(topic, groupId, cancellationToken).ConfigureAwait(false);

            // Reads ride out the same window: the committed offset comes back through the consumer.
            long? committed = await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0), cancellationToken)
                .ConfigureAwait(false);
            if (committed != MessagesPerPartition)
            {
                throw new InvalidOperationException(
                    $"Committed offset read back through the consumer: expected {MessagesPerPartition}, actual {committed}.");
            }

            await kafka.StartBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            crashedBrokerId = null;
        }
        finally
        {
            if (crashedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Admin reads issued right after a group coordinator is SIGKILLed. Cluster metadata keeps
    /// naming the dead broker for several seconds, so the coordinator lookup and the describe
    /// request fail at the transport. They must retry for the API timeout instead of three quick
    /// attempts ending in a raw <see cref="System.Net.Sockets.SocketException"/>.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task CoordinatorCrash_AdminReadsInsideStaleMetadataWindow_Succeed(
        CancellationToken cancellationToken)
    {
        string groupId = $"coordinator-crash-admin-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        int? crashedBrokerId = null;

        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(groupId, listener: null, cancellationToken)
            .ConfigureAwait(false);
        consumer.Subscribe(topic);
        // Built and used before the crash, so its metadata and connections name the coordinator.
        await using Admin.IAdminClient admin = kafka.CreateAdminClient();

        try
        {
            await ProduceRangeAsync(topic, startPerPartition: 0, MessagesPerPartition, cancellationToken)
                .ConfigureAwait(false);
            var nextOffsets = new Dictionary<int, long>();
            using (var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                drain.CancelAfter(s_convergenceTimeout);
                int consumed = 0;
                while (consumed < MessageCount)
                {
                    ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(2), drain.Token)
                        .ConfigureAwait(false);
                    if (result is not { } record)
                    {
                        continue;
                    }

                    nextOffsets[record.Partition] = record.Offset + 1;
                    consumed++;
                }
            }

            await consumer.CommitAsync(
                    nextOffsets.Select(pair => new TopicPartitionOffset(topic, pair.Key, pair.Value)).ToArray(),
                    cancellationToken)
                .ConfigureAwait(false);
            _ = await admin.DescribeConsumerGroupsAsync([groupId], cancellationToken).ConfigureAwait(false);

            crashedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(crashedBrokerId.Value, expectedCoordinatorId);
            await kafka.KillBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);

            // No wait for the coordinator to move: the reads start inside the window.
            IReadOnlyDictionary<string, Admin.GroupDescription> groups = await admin.DescribeConsumerGroupsAsync([groupId], cancellationToken)
                .ConfigureAwait(false);
            if (!groups.ContainsKey(groupId))
            {
                throw new InvalidOperationException($"DescribeConsumerGroups did not return group {groupId}.");
            }

            await AssertCommittedOffsetsAfterFailoverAsync(topic, groupId, cancellationToken).ConfigureAwait(false);

            await kafka.StartBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            crashedBrokerId = null;
        }
        finally
        {
            if (crashedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// A second member joins right after the coordinator is SIGKILLed. Unlike the surviving
    /// member, whose assignment is unchanged, the new member must initialize positions from the
    /// group's committed offsets (OffsetFetch) once it is assigned partitions. It must start at
    /// those offsets, neither failing its poll nor replaying committed records.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task CoordinatorCrash_SecondConsumerJoinsAndInitializesPositions(
        CancellationToken cancellationToken)
    {
        const int CommittedPerPartition = 5;
        string groupId = $"coordinator-crash-second-member-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        int? crashedBrokerId = null;
        using var scenarioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var firstRecords = new ConcurrentDictionary<(int Partition, long Offset), int>();
        var secondRecords = new ConcurrentDictionary<(int Partition, long Offset), int>();
        var firstListener = new AssignmentListener();
        var secondListener = new AssignmentListener();
        var consumeTasks = new List<Task>();

        await using IKafkaConsumer<string, string> first = await CreateConsumerAsync(groupId, firstListener, cancellationToken)
            .ConfigureAwait(false);
        await using IKafkaConsumer<string, string> second = await CreateConsumerAsync(groupId, secondListener, cancellationToken)
            .ConfigureAwait(false);
        first.Subscribe(topic);
        consumeTasks.Add(ConsumeAndCommitAsync(first, firstRecords, scenarioCancellation.Token));

        try
        {
            await ProduceRangeAsync(topic, startPerPartition: 0, CommittedPerPartition, cancellationToken)
                .ConfigureAwait(false);
            await WaitForProgressOrFailureAsync(
                    firstRecords,
                    expectedCount: PartitionCount * CommittedPerPartition,
                    consumeTasks,
                    cancellationToken)
                .ConfigureAwait(false);

            crashedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(crashedBrokerId.Value, expectedCoordinatorId);
            await kafka.KillBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);

            // Joins inside the stale-metadata window, then fetches the committed offsets for
            // whatever the moved coordinator assigns it.
            second.Subscribe(topic);
            consumeTasks.Add(ConsumeAndCommitAsync(second, secondRecords, scenarioCancellation.Token));

            _ = await kafka.WaitForGroupCoordinatorChangeAsync(groupId, crashedBrokerId.Value, cancellationToken)
                .ConfigureAwait(false);
            // Produce only once the group has split, so the second member owns partitions that
            // still have records to deliver.
            try
            {
                await WaitForStableAssignmentAsync(firstListener, secondListener, consumeTasks, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                // Tells a member that ignored its revocation target apart from a broker that
                // never computed a split (#4162).
                throw new TimeoutException(
                    $"{ex.Message}; broker view: {await DescribeGroupAsync(groupId, cancellationToken).ConfigureAwait(false)}",
                    ex);
            }

            await ProduceRangeAsync(
                    topic,
                    startPerPartition: CommittedPerPartition,
                    countPerPartition: MessagesPerPartition - CommittedPerPartition,
                    cancellationToken)
                .ConfigureAwait(false);

            long drainStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            while (firstRecords.Keys.Concat(secondRecords.Keys).Distinct().Count() < MessageCount)
            {
                foreach (Task task in consumeTasks)
                {
                    if (task.IsFaulted)
                    {
                        await task.ConfigureAwait(false);
                    }
                }

                if (System.Diagnostics.Stopwatch.GetElapsedTime(drainStarted) > s_convergenceTimeout + s_convergenceTimeout)
                {
                    throw new InvalidOperationException(
                        $"Group did not drain: first={firstRecords.Count}, second={secondRecords.Count}.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            }

            // The second member never saw the group before. A record below the offsets the first
            // member committed before the crash can reach it only through a failed OffsetFetch
            // falling back to auto.offset.reset=earliest.
            (int Partition, long Offset)[] replayed = secondRecords.Keys.Where(static key => key.Offset < CommittedPerPartition).ToArray();
            if (replayed.Length > 0)
            {
                throw new InvalidOperationException(
                    "Second member replayed committed records: " +
                    string.Join(", ", replayed.Select(static key => $"{key.Partition}@{key.Offset}")));
            }

            if (secondRecords.IsEmpty)
            {
                throw new InvalidOperationException("Second member never consumed from an assigned partition.");
            }

            await kafka.StartBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            crashedBrokerId = null;
        }
        finally
        {
            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(consumeTasks).ConfigureAwait(false);
            if (crashedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// A consumer with no committed offset starts right after its partition's leader is
    /// SIGKILLed. Position initialization resolves auto.offset.reset through ListOffsets on the
    /// leader, which cluster metadata keeps naming for several seconds. The poll must retry
    /// through that window instead of surfacing a raw transport failure, and must then deliver
    /// every record from the new leader.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task LeaderCrash_NoCommittedOffset_PositionInitRetries(CancellationToken cancellationToken)
    {
        const int RecordCount = 10;
        string groupId = $"leader-crash-position-init-{Guid.NewGuid():N}";
        string topic = await kafka.CreateReplicatedTopicAsync().ConfigureAwait(false);
        int? crashedBrokerId = null;

        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithAcks(Acks.All)
            .WithIdempotence(true)
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false))
        {
            for (int i = 0; i < RecordCount; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = i.ToString(),
                    Value = i.ToString()
                }, cancellationToken).ConfigureAwait(false);
            }
        }

        // Built before the crash so the consumer's metadata still names the dead leader.
        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(groupId, listener: null, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            crashedBrokerId = await kafka.GetPartitionLeaderIdAsync(topic, cancellationToken).ConfigureAwait(false);
            await kafka.KillBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);

            consumer.Subscribe(topic);
            var offsets = new List<long>();
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drain.CancelAfter(s_convergenceTimeout + s_convergenceTimeout);
            while (offsets.Count < RecordCount)
            {
                ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(2), drain.Token)
                    .ConfigureAwait(false);
                if (result is { } record)
                {
                    offsets.Add(record.Offset);
                }
            }

            if (!offsets.SequenceEqual(Enumerable.Range(0, RecordCount).Select(static offset => (long)offset)))
            {
                throw new InvalidOperationException(
                    $"Expected offsets 0..{RecordCount - 1} in order, actual {string.Join(",", offsets)}.");
            }

            await kafka.StartBrokerAsync(crashedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            crashedBrokerId = null;
        }
        finally
        {
            if (crashedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    [Test]
    [Timeout(240_000)]
    [SkipWhenNativeAot("Confluent.Kafka native delegate binding requires runtime reflection.")]
    public async Task ClassicCoordinatorFailover_CommitsResumeWithoutLossOrDuplicates(
        CancellationToken cancellationToken)
    {
        string groupId = $"classic-coordinator-failover-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        int? stoppedBrokerId = null;
        using var scenarioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var records = new ConcurrentDictionary<(int Partition, long Offset), int>();
        using ConfluentKafka.IConsumer<string, string> first = CreateClassicConsumer(groupId);
        using ConfluentKafka.IConsumer<string, string> second = CreateClassicConsumer(groupId);
        first.Subscribe(topic);
        second.Subscribe(topic);
        Task[] consumeTasks = new[]
        {
            ConsumeAndCommitClassicAsync(first, records, scenarioCancellation.Token),
            ConsumeAndCommitClassicAsync(second, records, scenarioCancellation.Token)
        };

        try
        {
            await ProduceRangeAsync(topic, startPerPartition: 0, countPerPartition: 5, cancellationToken)
                .ConfigureAwait(false);
            await WaitForProgressOrFailureAsync(
                    records,
                    expectedCount: PartitionCount * 5,
                    consumeTasks,
                    cancellationToken)
                .ConfigureAwait(false);

            stoppedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(stoppedBrokerId.Value, expectedCoordinatorId);
            await kafka.StopBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            _ = await kafka.WaitForGroupCoordinatorChangeAsync(
                    groupId,
                    stoppedBrokerId.Value,
                    cancellationToken)
                .ConfigureAwait(false);

            await ProduceRangeAsync(topic, startPerPartition: 5, countPerPartition: 15, cancellationToken)
                .ConfigureAwait(false);
            await WaitForProgressOrFailureAsync(records, MessageCount, consumeTasks, cancellationToken)
                .ConfigureAwait(false);

            await kafka.StartBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            stoppedBrokerId = null;

            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(consumeTasks).ConfigureAwait(false);
            AssertCompleteSequences(records);
            await AssertCommittedOffsetsAsync(topic, groupId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(consumeTasks).ConfigureAwait(false);
            if (stoppedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    [Test]
    [Timeout(240_000)]
    [SkipWhenNativeAot("Confluent.Kafka native delegate binding requires runtime reflection.")]
    public async Task ClassicCoordinatorFailover_HeartbeatsRediscoverAndConverge(
        CancellationToken cancellationToken)
    {
        string groupId = $"classic-coordinator-heartbeat-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        var firstListener = new AssignmentListener();
        var secondListener = new AssignmentListener();
        int? stoppedBrokerId = null;
        using var scenarioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using ConfluentKafka.IConsumer<string, string> first = CreateClassicConsumer(groupId, firstListener);
        using ConfluentKafka.IConsumer<string, string> second = CreateClassicConsumer(groupId, secondListener);
        first.Subscribe(topic);
        second.Subscribe(topic);
        Task[] pollTasks = new[]
        {
            PollClassicAsync(first, scenarioCancellation.Token),
            PollClassicAsync(second, scenarioCancellation.Token)
        };

        // librdkafka owns the truth about what each classic consumer holds. Deriving it from
        // the rebalance callbacks instead can wedge the wait forever on a set that a missed
        // or reordered callback left stale, with nothing but a test timeout to show for it.
        Func<HashSet<TopicPartition>> firstAssignment = () => ClassicAssignment(first);
        Func<HashSet<TopicPartition>> secondAssignment = () => ClassicAssignment(second);

        try
        {
            await WaitForStableAssignmentAsync(
                    firstAssignment, secondAssignment, pollTasks, cancellationToken)
                .ConfigureAwait(false);
            int revocationsBefore = firstListener.RevocationCount + secondListener.RevocationCount;
            stoppedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(stoppedBrokerId.Value, expectedCoordinatorId);

            await kafka.StopBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            _ = await kafka.WaitForGroupCoordinatorChangeAsync(
                    groupId,
                    stoppedBrokerId.Value,
                    cancellationToken)
                .ConfigureAwait(false);
            await AssertMembersSurviveCoordinatorMoveAsync(groupId, pollTasks, cancellationToken)
                .ConfigureAwait(false);
            await WaitForStableAssignmentAsync(
                    firstAssignment, secondAssignment, pollTasks, cancellationToken)
                .ConfigureAwait(false);

            int revocationsAfter = firstListener.RevocationCount + secondListener.RevocationCount;
            AssertNoRebalanceStorm(revocationsBefore, revocationsAfter);

            await kafka.StartBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            stoppedBrokerId = null;
        }
        finally
        {
            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(pollTasks).ConfigureAwait(false);
            if (stoppedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    [Test]
    [Timeout(240_000)]
    [SkipWhenNativeAot("Confluent.Kafka native delegate binding requires runtime reflection.")]
    public async Task ClassicCoordinatorFailover_DuringMemberJoin_Converges(
        CancellationToken cancellationToken)
    {
        string groupId = $"classic-coordinator-join-{Guid.NewGuid():N}";
        (string topic, int expectedCoordinatorId) = await CreateScenarioAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        var firstListener = new AssignmentListener();
        var secondListener = new AssignmentListener();
        int? stoppedBrokerId = null;
        using var scenarioCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using ConfluentKafka.IConsumer<string, string> first = CreateClassicConsumer(groupId, firstListener);
        first.Subscribe(topic);
        Task firstPoll = PollClassicAsync(first, scenarioCancellation.Token);
        Task? secondPoll = null;
        ConfluentKafka.IConsumer<string, string>? second = null;

        try
        {
            // As above: read the assignments from librdkafka, not from the callbacks.
            await WaitForAssignmentCountAsync(
                    () => ClassicAssignment(first), PartitionCount, [firstPoll], cancellationToken)
                .ConfigureAwait(false);
            stoppedBrokerId = await kafka.GetGroupCoordinatorIdAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            AssertExpectedCoordinator(stoppedBrokerId.Value, expectedCoordinatorId);
            await kafka.StopBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);

            second = CreateClassicConsumer(groupId, secondListener);
            second.Subscribe(topic);
            secondPoll = PollClassicAsync(second, scenarioCancellation.Token);
            _ = await kafka.WaitForGroupCoordinatorChangeAsync(
                    groupId,
                    stoppedBrokerId.Value,
                    cancellationToken)
                .ConfigureAwait(false);
            await WaitForStableAssignmentAsync(
                    () => ClassicAssignment(first),
                    () => ClassicAssignment(second!),
                    [firstPoll, secondPoll],
                    cancellationToken)
                .ConfigureAwait(false);

            TopicPartition[] overlap = ClassicAssignment(first).Intersect(ClassicAssignment(second)).ToArray();
            await Assert.That(overlap).IsEmpty();

            await kafka.StartBrokerAsync(stoppedBrokerId.Value, cancellationToken).ConfigureAwait(false);
            stoppedBrokerId = null;
        }
        finally
        {
            scenarioCancellation.Cancel();
            await ObserveCancellationAsync(secondPoll is null ? [firstPoll] : [firstPoll, secondPoll])
                .ConfigureAwait(false);
            second?.Dispose();
            if (stoppedBrokerId is { } brokerId)
            {
                await kafka.StartBrokerAsync(brokerId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task<(string Topic, int CoordinatorId)> CreateScenarioAsync(
        string groupId,
        CancellationToken cancellationToken)
    {
        int coordinatorId = await kafka.FindGroupCoordinatorIdAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        string topic = await kafka.CreateDistributedReplicatedTopicAsync(
                PartitionCount,
                excludedLeaderId: coordinatorId)
            .ConfigureAwait(false);
        return (topic, coordinatorId);
    }

    private static void AssertExpectedCoordinator(int actualCoordinatorId, int expectedCoordinatorId)
    {
        if (actualCoordinatorId != expectedCoordinatorId)
        {
            throw new InvalidOperationException(
                $"FindCoordinator changed before failover: expected broker {expectedCoordinatorId}, " +
                $"actual broker {actualCoordinatorId}.");
        }
    }

    private static void AssertNoRebalanceStorm(int revocationsBefore, int revocationsAfter)
    {
        int failoverRevocations = revocationsAfter - revocationsBefore;
        if (failoverRevocations > 2)
        {
            throw new InvalidOperationException(
                $"Coordinator failover caused a rebalance storm: {failoverRevocations} revocations.");
        }
    }

    private async Task<IKafkaConsumer<string, string>> CreateConsumerAsync(
        string groupId,
        IRebalanceListener? listener,
        CancellationToken cancellationToken)
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithGroupId(groupId)
            .WithClientId($"coordinator-failover-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithSessionTimeout(s_sessionTimeout)
            .WithHeartbeatInterval(TimeSpan.FromSeconds(1))
            .WithDefaultApiTimeout(TimeSpan.FromSeconds(45))
            .WithLoggerFactory(CreateConsumerLoggerFactory());
        if (listener is not null)
        {
            builder.WithRebalanceListener(listener);
        }

        return await builder.BuildAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Coordinator heartbeats, assignment updates and epoch changes log at Debug. A failover
    /// convergence failure is diagnosable only from that sequence, so these consumers keep it.
    /// </summary>
    private static ILoggerFactory CreateConsumerLoggerFactory()
    {
        return LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddFilter("Dekaf.Consumer", LogLevel.Debug);
            builder.AddTUnit(TestContext.Current!, LogLevel.Debug);
        });
    }

    private ConfluentKafka.IConsumer<string, string> CreateClassicConsumer(
        string groupId,
        AssignmentListener? listener = null)
    {
        ConfluentKafka.ConsumerBuilder<string, string> builder = new ConfluentKafka.ConsumerBuilder<string, string>(new ConfluentKafka.ConsumerConfig
        {
            BootstrapServers = kafka.BootstrapServers,
            GroupId = groupId,
            ClientId = $"classic-coordinator-failover-{Guid.NewGuid():N}",
            GroupProtocol = ConfluentKafka.GroupProtocol.Classic,
            PartitionAssignmentStrategy = ConfluentKafka.PartitionAssignmentStrategy.Range,
            AutoOffsetReset = ConfluentKafka.AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            SessionTimeoutMs = (int)s_sessionTimeout.TotalMilliseconds,
            HeartbeatIntervalMs = 1_000,
            // Keep native state changes for the next convergence failure. Native callbacks
            // lack TUnit's execution context, so the owning test writes the bounded log later.
            Debug = "cgrp,metadata,topic"
        }).SetLogHandler((consumer, message) =>
        {
            _classicDiagnostics.Enqueue($"{DateTimeOffset.UtcNow:O} {message.Name} {message.Facility}: {message.Message}");
            // Concurrent callbacks can briefly overshoot this target by the number of writers.
            if (_classicDiagnostics.Count > ClassicDiagnosticCapacity)
            {
                _classicDiagnostics.TryDequeue(out _);
            }
        });
        if (listener is not null)
        {
            builder
                .SetPartitionsAssignedHandler((_, partitions) => listener.Assign(
                    partitions.Select(static partition =>
                        new TopicPartition(partition.Topic, partition.Partition.Value))))
                .SetPartitionsRevokedHandler((_, partitions) => listener.Revoke(
                    partitions.Select(static partition =>
                        new TopicPartition(partition.Topic, partition.Partition.Value))))
                .SetPartitionsLostHandler((_, partitions) => listener.Lose(
                    partitions.Select(static partition =>
                        new TopicPartition(partition.Topic, partition.Partition.Value))));
        }

        return builder.Build();
    }

    private async Task ProduceRangeAsync(
        string topic,
        int startPerPartition,
        int countPerPartition,
        CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithAcks(Acks.All)
            .WithIdempotence(true)
            .WithRequestTimeout(TimeSpan.FromSeconds(5))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(60))
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);

        for (int partition = 0; partition < PartitionCount; partition++)
        {
            for (int offset = startPerPartition; offset < startPerPartition + countPerPartition; offset++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = partition,
                    Key = $"{partition}:{offset}",
                    Value = offset.ToString()
                }, cancellationToken).ConfigureAwait(false);
            }
        }

        await producer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ConsumeAsync(
        IKafkaConsumer<string, string> consumer,
        ConcurrentDictionary<(int Partition, long Offset), int> records,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(2), cancellationToken)
                .ConfigureAwait(false);
            if (result is { } record)
            {
                records.AddOrUpdate((record.Partition, record.Offset), 1, static (_, count) => count + 1);
            }
        }
    }

    private static async Task ConsumeAndCommitAsync(
        IKafkaConsumer<string, string> consumer,
        ConcurrentDictionary<(int Partition, long Offset), int> records,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(2), cancellationToken)
                .ConfigureAwait(false);
            if (result is not { } record)
            {
                continue;
            }

            records.AddOrUpdate((record.Partition, record.Offset), 1, static (_, count) => count + 1);
            await consumer.CommitAsync([
                new TopicPartitionOffset(record.Topic, record.Partition, record.Offset + 1)
            ], cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task ConsumeAndCommitClassicAsync(
        ConfluentKafka.IConsumer<string, string> consumer,
        ConcurrentDictionary<(int Partition, long Offset), int> records,
        CancellationToken cancellationToken)
    {
        return Task.Factory.StartNew(
            () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    ConfluentKafka.ConsumeResult<string, string>? result = ConsumeClassicTolerant(consumer, TimeSpan.FromMilliseconds(200));
                    if (result is null)
                    {
                        continue;
                    }

                    if (!CommitClassicWithRetry(
                            consumer,
                            result.TopicPartitionOffset,
                            cancellationToken))
                    {
                        continue;
                    }

                    records.AddOrUpdate(
                        (result.Partition.Value, result.Offset.Value),
                        1,
                        static (_, count) => count + 1);
                }
            },
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static ConfluentKafka.ConsumeResult<string, string>? ConsumeClassicTolerant(
        ConfluentKafka.IConsumer<string, string> consumer,
        TimeSpan timeout)
    {
        try
        {
            return consumer.Consume(timeout);
        }
        catch (ConfluentKafka.ConsumeException exception) when (IsUnknownTopicError(exception.Error.Code))
        {
            // Metadata for the freshly created topic has not reached every broker yet.
            // librdkafka surfaces this as an error event but keeps refreshing metadata,
            // so treat it like an empty poll instead of a fatal consume failure.
            return null;
        }
    }

    private static bool CommitClassicWithRetry(
        ConfluentKafka.IConsumer<string, string> consumer,
        ConfluentKafka.TopicPartitionOffset consumed,
        CancellationToken cancellationToken)
    {
        var committed = new ConfluentKafka.TopicPartitionOffset(
            consumed.TopicPartition,
            consumed.Offset + 1);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                consumer.Commit([committed]);
                return true;
            }
            catch (ConfluentKafka.TopicPartitionOffsetException exception) when (exception.Results.All(static result =>
                    IsTransientCoordinatorError(result.Error.Code)))
            {
                Thread.Sleep(50);
            }
            catch (ConfluentKafka.KafkaException exception) when (IsTransientCoordinatorError(exception.Error.Code))
            {
                Thread.Sleep(50);
            }
            catch (ConfluentKafka.KafkaException exception) when (IsRejoinError(exception.Error.Code))
            {
                try
                {
                    consumer.Seek(consumed);
                }
                catch (Exception seekException) when (seekException is ConfluentKafka.KafkaException or InvalidOperationException)
                {
                    // An eager rebalance already revoked the partition. Its next owner resumes
                    // from the last successful commit, so this record will be delivered again.
                }

                return false;
            }
        }
    }

    private static bool IsUnknownTopicError(ConfluentKafka.ErrorCode errorCode)
    {
        return errorCode.ToString() is
            "UnknownTopicOrPart" or
            "Local_UnknownTopic";
    }

    private static bool IsTransientCoordinatorError(ConfluentKafka.ErrorCode errorCode)
    {
        return errorCode.ToString() is
            "CoordinatorLoadInProgress" or
            "CoordinatorNotAvailable" or
            "NotCoordinator" or
            "Local_AllBrokersDown" or
            "Local_Transport" or
            "Local_TimedOut" or
            "Local_WaitCoord";
    }

    private static bool IsRejoinError(ConfluentKafka.ErrorCode errorCode)
    {
        return errorCode.ToString() is
            "IllegalGeneration" or
            "UnknownMemberId" or
            "RebalanceInProgress";
    }

    private static async Task PollAsync(
        IKafkaConsumer<string, string> consumer,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            _ = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task PollClassicAsync(
        ConfluentKafka.IConsumer<string, string> consumer,
        CancellationToken cancellationToken)
    {
        return Task.Factory.StartNew(
            () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    _ = ConsumeClassicTolerant(consumer, TimeSpan.FromMilliseconds(200));
                }
            },
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Polls <paramref name="condition"/> until it holds, one of the background tasks faults,
    /// or <see cref="s_convergenceTimeout"/> elapses. On timeout the failure carries
    /// <paramref name="describeState"/>, so a stuck group names the state it was stuck in.
    /// </summary>
    private static async Task WaitForConvergenceAsync(
        Func<bool> condition,
        Func<string> describeState,
        IReadOnlyList<Task> backgroundTasks,
        CancellationToken cancellationToken)
    {
        long startedAt = TimeProvider.System.GetTimestamp();
        while (!condition())
        {
            Task? failed = backgroundTasks.FirstOrDefault(static task => task.IsFaulted);
            if (failed is not null)
            {
                await failed.ConfigureAwait(false);
            }

            if (TimeProvider.System.GetElapsedTime(startedAt) >= s_convergenceTimeout)
            {
                throw new TimeoutException(
                    $"Did not converge within {s_convergenceTimeout.TotalSeconds:F0}s: {describeState()}");
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task WaitForProgressOrFailureAsync(
        ConcurrentDictionary<(int Partition, long Offset), int> records,
        int expectedCount,
        IReadOnlyList<Task> consumeTasks,
        CancellationToken cancellationToken)
    {
        return WaitForConvergenceAsync(
            () => records.Count >= expectedCount,
            () => $"consumed {records.Count} of {expectedCount} expected records",
            consumeTasks,
            cancellationToken);
    }

    /// <summary>
    /// Waits until the two members between them own every partition exactly once, each owning
    /// at least one. One member owning every partition is the state before the other has
    /// joined, not a settled split, so it must not end the wait. The
    /// assignment snapshots are taken from the consumers themselves where the client exposes
    /// them, so a missed rebalance callback cannot leave the wait chasing a stale set.
    /// </summary>
    private static Task WaitForStableAssignmentAsync(
        AssignmentListener first,
        AssignmentListener second,
        IReadOnlyList<Task> pollTasks,
        CancellationToken cancellationToken)
    {
        return WaitForStableAssignmentAsync(
            () => first.Assignment, () => second.Assignment, pollTasks, cancellationToken);
    }

    private static Task WaitForAssignmentCountAsync(
        AssignmentListener listener,
        int expectedCount,
        IReadOnlyList<Task> pollTasks,
        CancellationToken cancellationToken)
    {
        return WaitForAssignmentCountAsync(
            () => listener.Assignment, expectedCount, pollTasks, cancellationToken);
    }

    private static Task WaitForStableAssignmentAsync(
        Func<HashSet<TopicPartition>> first,
        Func<HashSet<TopicPartition>> second,
        IReadOnlyList<Task> pollTasks,
        CancellationToken cancellationToken)
    {
        return WaitForConvergenceAsync(
            () =>
            {
                HashSet<TopicPartition> firstAssignment = first();
                HashSet<TopicPartition> secondAssignment = second();
                return firstAssignment.Count > 0
                       && secondAssignment.Count > 0
                       && firstAssignment.Count + secondAssignment.Count == PartitionCount
                       && !firstAssignment.Overlaps(secondAssignment);
            },
            () => $"assignment never settled on {PartitionCount} distinct partitions " +
                  $"(first: [{Describe(first())}], second: [{Describe(second())}])",
            pollTasks,
            cancellationToken);
    }

    private async Task<string> DescribeGroupAsync(string groupId, CancellationToken cancellationToken)
    {
        try
        {
            await using Admin.IAdminClient admin = kafka.CreateAdminClient();
            IReadOnlyDictionary<string, Admin.GroupDescription> groups = await admin.DescribeConsumerGroupsAsync([groupId], cancellationToken)
                .ConfigureAwait(false);
            if (!groups.TryGetValue(groupId, out Admin.GroupDescription? group))
            {
                return "group not found";
            }

            return $"state {group.State}, group epoch {group.GroupEpoch}, assignment epoch {group.AssignmentEpoch}, members " +
                   string.Join("; ", group.Members.Select(static member =>
                       $"{member.MemberId} epoch {member.MemberEpoch} " +
                       $"owns [{Describe(member.Assignment ?? [])}] " +
                       $"target [{Describe(member.TargetAssignment ?? [])}]"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"describe failed: {ex.Message}";
        }
    }

    private static string Describe(IEnumerable<TopicPartition> assignment)
    {
        return string.Join(", ", assignment.Select(static tp => tp.Partition).Order());
    }

    private static HashSet<TopicPartition> ClassicAssignment(
        ConfluentKafka.IConsumer<string, string> consumer)
    {
        return consumer.Assignment
            .Select(static topicPartition =>
                new TopicPartition(topicPartition.Topic, topicPartition.Partition.Value))
            .ToHashSet();
    }

    private async Task AssertMembersSurviveCoordinatorMoveAsync(
        string groupId,
        IReadOnlyList<Task> pollTasks,
        CancellationToken cancellationToken,
        int expectedMemberCount = 2)
    {
        await using Admin.IAdminClient admin = kafka.CreateAdminClient();
        long startedAt = TimeProvider.System.GetTimestamp();
        int memberCount = 0;

        while (TimeProvider.System.GetElapsedTime(startedAt) < s_coordinatorRecoveryTimeout)
        {
            Task? failed = pollTasks.FirstOrDefault(static task => task.IsFaulted);
            if (failed is not null)
            {
                await failed.ConfigureAwait(false);
            }

            IReadOnlyDictionary<string, Admin.GroupDescription> groups = await admin.DescribeConsumerGroupsAsync([groupId], cancellationToken)
                .ConfigureAwait(false);
            memberCount = groups.TryGetValue(groupId, out Admin.GroupDescription? group) ? group.Members.Count : 0;
            if (memberCount == expectedMemberCount)
            {
                return;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"Expected {expectedMemberCount} group member(s) to survive coordinator failover; actual count {memberCount}.");
    }

    private static Task WaitForAssignmentCountAsync(
        Func<HashSet<TopicPartition>> assignment,
        int expectedCount,
        IReadOnlyList<Task> pollTasks,
        CancellationToken cancellationToken)
    {
        return WaitForConvergenceAsync(
            () => assignment().Count == expectedCount,
            () => $"expected {expectedCount} assigned partitions, actual [{Describe(assignment())}]",
            pollTasks,
            cancellationToken);
    }

    private static async Task ObserveCancellationAsync(IEnumerable<Task> tasks)
    {
        foreach (Task task in tasks)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
    }

    private static void AssertCompleteSequences(
        IReadOnlyDictionary<(int Partition, long Offset), int> records)
    {
        for (int partition = 0; partition < PartitionCount; partition++)
        {
            for (int offset = 0; offset < MessagesPerPartition; offset++)
            {
                if (!records.TryGetValue((partition, offset), out int count) || count != 1)
                {
                    throw new InvalidOperationException(
                        $"Expected {partition}:{offset} exactly once; actual count {count}.");
                }
            }
        }
    }

    /// <summary>
    /// Every expected record was delivered at least once. Nothing is committed in the crash
    /// scenario, so a legitimate position reset after the group moves may redeliver; liveness,
    /// not exactly-once, is the property under test there.
    /// </summary>
    private static void AssertNoRecordLoss(
        IReadOnlyDictionary<(int Partition, long Offset), int> records)
    {
        for (int partition = 0; partition < PartitionCount; partition++)
        {
            for (int offset = 0; offset < MessagesPerPartition; offset++)
            {
                if (!records.ContainsKey((partition, offset)))
                {
                    throw new InvalidOperationException($"Record {partition}:{offset} was never delivered.");
                }
            }
        }
    }

    /// <summary>
    /// Asserts the committed offsets right after the group coordinator failed over. The commit
    /// was acknowledged (the synchronous CommitAsync completed) before the crash, so its record
    /// is in the new coordinator's log. The new group coordinator serves a non-stable OffsetFetch
    /// as a read at its last committed offset, which it takes from the partition's high
    /// watermark. Just after it takes over, that high watermark can still be below the commit
    /// record until the remaining follower fetches, so the broker answers successfully without
    /// those offsets.
    /// <para>
    /// The broker does not always catch up on its own. Its coordinator runtime reads the high
    /// watermark while it loads the partition, but registers its high-watermark listener only
    /// once the load has completed (CoordinatorRuntime.transitionTo(ACTIVE)). A high watermark
    /// that advances in between is never applied, and the coordinator keeps serving the stale
    /// read until the next high-watermark change, which takes a write to that partition. Nothing
    /// in this scenario writes there: a steady KIP-848 heartbeat appends no records. So after a
    /// read that misses offsets, an offset commit for another group that maps to the same
    /// <c>__consumer_offsets</c> partition is appended. Its replication advances the high
    /// watermark past the original commit. The commits of the group under test are left as they
    /// are, so the read still proves that the pre-crash commit survived the failover.
    /// </para>
    /// <para>
    /// Every read that misses offsets is recorded with its timing and the duration of the
    /// commit that follows it. The <c>__consumer_offsets</c> partition (leader, ISR, high
    /// watermark) and the coordinator of both groups are captured after the first of those
    /// commits and again on failure, so a failure shows whether the commits reached the group's
    /// partition and advanced its high watermark.
    /// </para>
    /// An offset with a wrong value, or any error the admin client raises, still fails
    /// immediately.
    /// </summary>
    private async Task AssertCommittedOffsetsAfterFailoverAsync(
        string topic,
        string groupId,
        CancellationToken cancellationToken)
    {
        await using Admin.IAdminClient admin = kafka.CreateAdminClient();
        var visibility = System.Diagnostics.Stopwatch.StartNew();
        string highWatermarkWriteGroupId = GroupOnSameOffsetsPartition(groupId);
        var missedReads = new List<string>();
        string? stateAfterFirstMiss = null;
        for (int read = 1; ; read++)
        {
            IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync(groupId, cancellationToken)
                .ConfigureAwait(false);
            var missingPartitions = new List<int>();
            for (int partition = 0; partition < PartitionCount; partition++)
            {
                var topicPartition = new TopicPartition(topic, partition);
                if (!committed.TryGetValue(topicPartition, out long offset))
                {
                    missingPartitions.Add(partition);
                    continue;
                }

                if (offset != MessagesPerPartition)
                {
                    throw new InvalidOperationException(
                        $"Committed offset for {topicPartition} expected {MessagesPerPartition}, actual {offset}.");
                }
            }

            if (missingPartitions.Count == 0)
            {
                if (read > 1)
                {
                    Console.WriteLine(
                        $"Committed offsets became visible on read {read}, {visibility.Elapsed.TotalMilliseconds:F0} ms after the first. " +
                        $"After the first miss: {stateAfterFirstMiss}. Missed reads: {FormatMissedReads(missedReads)}.");
                }

                return;
            }

            string readSummary = $"read {read} at {visibility.Elapsed.TotalMilliseconds:F0} ms: {committed.Count} offsets, " +
                $"missing [{string.Join(',', missingPartitions)}]";
            if (visibility.Elapsed > TimeSpan.FromSeconds(30))
            {
                missedReads.Add(readSummary);
                string stateNow = await DescribeOffsetsPartitionAsync(admin, groupId, highWatermarkWriteGroupId, cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Committed offsets for group {groupId} were still missing 30 s after the coordinator failed over. " +
                    $"After the first miss: {stateAfterFirstMiss ?? "not captured"}. Now: {stateNow}. Missed reads: {FormatMissedReads(missedReads)}.");
            }

            // Advances the high watermark of the group's __consumer_offsets partition (see above).
            long commitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                await admin.AlterConsumerGroupOffsetsAsync(
                        highWatermarkWriteGroupId,
                        [new TopicPartitionOffset(topic, 0, read)],
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                missedReads.Add(readSummary);
                throw new InvalidOperationException(
                    $"The commit for {highWatermarkWriteGroupId} after read {read} failed after " +
                    $"{System.Diagnostics.Stopwatch.GetElapsedTime(commitStarted).TotalMilliseconds:F0} ms. " +
                    $"After the first miss: {stateAfterFirstMiss ?? "not captured"}. Missed reads: {FormatMissedReads(missedReads)}.",
                    exception);
            }

            missedReads.Add(
                $"{readSummary}, then the other group's commit took " +
                $"{System.Diagnostics.Stopwatch.GetElapsedTime(commitStarted).TotalMilliseconds:F0} ms");
            stateAfterFirstMiss ??= await DescribeOffsetsPartitionAsync(admin, groupId, highWatermarkWriteGroupId, cancellationToken)
                .ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Describes the <c>__consumer_offsets</c> partition that <paramref name="groupId"/> maps to:
    /// its leader, ISR and high watermark, and the coordinator the cluster reports for
    /// <paramref name="groupId"/> and <paramref name="highWatermarkWriteGroupId"/>, which must be
    /// the same broker. Each lookup that fails is reported in place of its value, because the
    /// cluster is still failing over. The lookups share a short deadline, so a slow broker cannot
    /// hold up the workaround commits or use up the test's time before the failure is reported.
    /// </summary>
    private static async Task<string> DescribeOffsetsPartitionAsync(
        Admin.IAdminClient admin,
        string groupId,
        string highWatermarkWriteGroupId,
        CancellationToken cancellationToken)
    {
        const string OffsetsTopic = "__consumer_offsets";
        var deadline = TimeSpan.FromSeconds(5);
        int partition = OffsetsTopicPartition(groupId);
        var offsetsPartition = new TopicPartition(OffsetsTopic, partition);
        using var lookups = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lookups.CancelAfter(deadline);

        string coordinators = $"coordinator {await CoordinatorAsync(groupId).ConfigureAwait(false)}, " +
            $"{highWatermarkWriteGroupId} coordinator {await CoordinatorAsync(highWatermarkWriteGroupId).ConfigureAwait(false)}";

        string leadership;
        try
        {
            IReadOnlyDictionary<string, Admin.TopicDescription> topics = await admin.DescribeTopicsAsync([OffsetsTopic], lookups.Token)
                .ConfigureAwait(false);
            Metadata.PartitionInfo? info = topics.GetValueOrDefault(OffsetsTopic)?.Partitions
                .FirstOrDefault(candidate => candidate.PartitionIndex == partition);
            leadership = info is null
                ? "partition not described"
                : $"leader {info.LeaderId} epoch {info.LeaderEpoch}, isr [{string.Join(',', info.IsrNodes)}]";
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            leadership = $"leader unknown ({Failure(exception)})";
        }

        string highWatermark;
        try
        {
            IReadOnlyDictionary<TopicPartition, Admin.ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(
                    [new Admin.TopicPartitionOffsetSpec { TopicPartition = offsetsPartition, Spec = Admin.OffsetSpec.Latest }],
                    cancellationToken: lookups.Token)
                .ConfigureAwait(false);
            highWatermark = offsets.TryGetValue(offsetsPartition, out Admin.ListOffsetsResultInfo? result)
                ? result.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "not reported";
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            highWatermark = $"unknown ({Failure(exception)})";
        }

        return $"{OffsetsTopic}-{partition}: {leadership}, high watermark {highWatermark}; {groupId} {coordinators}";

        async Task<string> CoordinatorAsync(string id)
        {
            try
            {
                IReadOnlyDictionary<string, Admin.GroupDescription> groups = await admin.DescribeConsumerGroupsAsync([id], lookups.Token)
                    .ConfigureAwait(false);
                return groups.GetValueOrDefault(id)?.CoordinatorId?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    ?? "not reported";
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                return $"unknown ({Failure(exception)})";
            }
        }

        string Failure(Exception exception)
        {
            return lookups.IsCancellationRequested
                ? $"no answer within the {deadline.TotalSeconds:F0} s diagnostic deadline"
                : $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    /// <summary>
    /// The missed reads of <see cref="AssertCommittedOffsetsAfterFailoverAsync"/>: the first and
    /// last ten, because a 30 s budget at one read every 250 ms misses about a hundred times.
    /// </summary>
    private static string FormatMissedReads(List<string> missedReads)
    {
        const int Shown = 10;
        return missedReads.Count <= 2 * Shown
            ? string.Join("; ", missedReads)
            : $"{string.Join("; ", missedReads.Take(Shown))}; ({missedReads.Count - (2 * Shown)} more); " +
                string.Join("; ", missedReads.Skip(missedReads.Count - Shown));
    }

    /// <summary>
    /// A group id whose offsets live in the same <c>__consumer_offsets</c> partition as
    /// <paramref name="groupId"/>'s. The broker maps a group to
    /// <c>Utils.abs(groupId.hashCode()) % offsets.topic.num.partitions</c>
    /// (GroupCoordinatorService.partitionFor). <c>Utils.abs</c> is <c>Math.abs</c> with
    /// <c>Integer.MIN_VALUE</c> mapped to 0, not <c>hash &amp; 0x7fffffff</c>: the two disagree
    /// for every negative hash code, so masking sent about half of these writes to another
    /// partition.
    /// </summary>
    private static string GroupOnSameOffsetsPartition(string groupId)
    {
        int partition = OffsetsTopicPartition(groupId);
        for (int suffix = 0; ; suffix++)
        {
            string candidate = $"{groupId}-hw-{suffix}";
            if (OffsetsTopicPartition(candidate) == partition)
            {
                return candidate;
            }
        }
    }

    private static int OffsetsTopicPartition(string groupId)
    {
        // Java's String.hashCode over UTF-16 code units, with int overflow.
        int hash = 0;
        foreach (char c in groupId)
        {
            hash = unchecked((31 * hash) + c);
        }

        return (hash == int.MinValue ? 0 : Math.Abs(hash)) % RackAwareKafkaContainer.OffsetsTopicPartitionCount;
    }

    private async Task AssertCommittedOffsetsAsync(
        string topic,
        string groupId,
        CancellationToken cancellationToken)
    {
        await using Admin.IAdminClient admin = kafka.CreateAdminClient();
        IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync(groupId, cancellationToken)
            .ConfigureAwait(false);
        for (int partition = 0; partition < PartitionCount; partition++)
        {
            var topicPartition = new TopicPartition(topic, partition);
            if (!committed.TryGetValue(topicPartition, out long offset) || offset != MessagesPerPartition)
            {
                throw new InvalidOperationException(
                    $"Committed offset for {topicPartition} expected {MessagesPerPartition}, actual " +
                    $"{(committed.TryGetValue(topicPartition, out offset) ? offset : -1)}.");
            }
        }
    }

    private sealed class AssignmentListener : IRebalanceListener
    {
        private readonly ConcurrentDictionary<TopicPartition, byte> _assignment = new();
        private int _revocationCount;

        public HashSet<TopicPartition> Assignment => _assignment.Keys.ToHashSet();
        public int RevocationCount => Volatile.Read(ref _revocationCount);

        public void Assign(IEnumerable<TopicPartition> partitions)
        {
            foreach (TopicPartition partition in partitions)
            {
                _assignment[partition] = 0;
            }
        }

        public void Revoke(IEnumerable<TopicPartition> partitions)
        {
            Interlocked.Increment(ref _revocationCount);
            Remove(partitions);
        }

        public void Lose(IEnumerable<TopicPartition> partitions)
        {
            Remove(partitions);
        }

        public ValueTask OnPartitionsAssignedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            Assign(partitions);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            Revoke(partitions);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            Lose(partitions);
            return ValueTask.CompletedTask;
        }

        private void Remove(IEnumerable<TopicPartition> partitions)
        {
            foreach (TopicPartition partition in partitions)
            {
                _assignment.TryRemove(partition, out _);
            }
        }
    }
}
