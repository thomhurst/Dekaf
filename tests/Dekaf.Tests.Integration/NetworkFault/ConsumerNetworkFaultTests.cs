using System.Diagnostics;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration.NetworkFault;

/// <summary>
/// Consumer behaviour under TCP-level faults a killed broker never produces. Faults go through
/// the consumer proxy only; records are seeded through the separate producer proxy.
/// </summary>
[ClassDataSource<TransactionFaultKafkaContainer>(Shared = SharedType.PerTestSession)]
[Category("NetworkPartition")]
[NotInParallel("TransactionFaultKafkaContainer")]
public sealed class ConsumerNetworkFaultTests(TransactionFaultKafkaContainer kafka)
{
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromMinutes(3);

    [Test]
    public async Task Join_BlackHoledCoordinator_StaysBoundedByTheRebalanceTimeoutAndRecovers()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        await SeedAsync(topic, ["only-value"], cancellationToken);
        var rebalanceTimeout = TimeSpan.FromSeconds(8);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId($"network-fault-join-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithRebalanceTimeout(rebalanceTimeout)
            .WithRequestTimeout(TimeSpan.FromSeconds(2))
            .WithConnectionTimeout(TimeSpan.FromSeconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        try
        {
            await kafka.AddTimeoutAsync(ToxiproxyLane.Consumer, cancellationToken);
            var stopwatch = Stopwatch.StartNew();

            // The poll either waits out its own timeout or reports the join failure; it must do
            // one of the two within the rebalance timeout, and a failure must be a Kafka error,
            // never the raw socket or timer exception underneath it.
            Exception? failure = null;
            ConsumeResult<string, string>? duringFault = null;
            try
            {
                duringFault = await consumer.ConsumeOneAsync(rebalanceTimeout, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = ex;
            }

            await Assert.That(stopwatch.Elapsed).IsLessThan(rebalanceTimeout + TimeSpan.FromSeconds(10));
            await Assert.That(duringFault).IsNull();
            if (failure is not null)
            {
                await Assert.That(failure).IsAssignableTo<KafkaException>();
            }
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        // The same consumer instance joins and consumes once the coordinator is reachable.
        ConsumeResult<string, string> recovered = await ConsumeNextAsync(consumer, TimeSpan.FromSeconds(90), cancellationToken);
        await Assert.That(recovered.Value).IsEqualTo("only-value");
    }

    [Test]
    public async Task Subscribe_WhileStable_HeartbeatCarryingTheChangeLost_IsResentAndAssignsTheNewTopic()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string firstTopic = await kafka.CreateTestTopicAsync();
        string addedTopic = await kafka.CreateTestTopicAsync();
        await SeedAsync(firstTopic, ["first-topic"], cancellationToken);
        await SeedAsync(addedTopic, ["added-topic"], cancellationToken);

        int subscriptionChanged = 0;
        int heartbeatSentAfterChange = 0;
        var heartbeatFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var logs = new CapturingLoggerProvider(entry =>
        {
            if (Volatile.Read(ref subscriptionChanged) == 0)
            {
                return;
            }

            if (entry.Message.StartsWith("Sending ConsumerGroupHeartbeat request", StringComparison.Ordinal))
            {
                Volatile.Write(ref heartbeatSentAfterChange, 1);
            }
            else if (entry.Message == "Heartbeat failed")
            {
                heartbeatFailed.TrySetResult();
            }
        });
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(logs);
        });

        // The broker's default 45 s session outlasts the outage, so the member keeps its
        // membership and no rejoin resends the full subscription on its behalf. The request
        // timeout is longer than the 5 s heartbeat interval: a shorter one lets another request
        // that is in flight time out first and close the connection, and then the heartbeat
        // fails while connecting, before a request carrying the change is built.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId($"network-fault-resubscribe-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithRequestTimeout(TimeSpan.FromSeconds(10))
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(firstTopic);

        ConsumeResult<string, string> first = await ConsumeNextAsync(consumer, TimeSpan.FromSeconds(60), cancellationToken);
        await Assert.That(first.Topic).IsEqualTo(firstTopic);

        try
        {
            // Requests never reach the broker, so the heartbeat carrying the new topics is sent
            // on the open coordinator connection, times out, and the broker keeps the old
            // subscription.
            await kafka.AddTimeoutAsync(
                ToxiproxyLane.Consumer,
                cancellationToken,
                direction: ToxiproxyDirection.Upstream);
            consumer.Subscribe(firstTopic, addedTopic);
            Volatile.Write(ref subscriptionChanged, 1);
            await heartbeatFailed.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        await Assert.That(Volatile.Read(ref heartbeatSentAfterChange)).IsEqualTo(1);

        // Only a later heartbeat that resends the topics gets the added topic assigned. The
        // uncommitted record from the first topic can be delivered again first.
        var deadline = Stopwatch.StartNew();
        ConsumeResult<string, string> added;
        do
        {
            TimeSpan remaining = TimeSpan.FromSeconds(60) - deadline.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"No record from {addedTopic} was consumed within 60 s.");
            }

            added = await ConsumeNextAsync(consumer, remaining, cancellationToken);
        }
        while (added.Topic == firstTopic);

        await Assert.That(added.Topic).IsEqualTo(addedTopic);
        await Assert.That(added.Value).IsEqualTo("added-topic");
    }

    [Test]
    public async Task CommitAsync_ConnectionResetDuringTheCommit_SucceedsWithinTheApiTimeout()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"network-fault-commit-{Guid.NewGuid():N}";
        await SeedAsync(topic, ["first", "second"], cancellationToken);

        using var handshakes = new ConnectionHandshakeObserver();
        using ILoggerFactory loggerFactory = handshakes.CreateLoggerFactory();

        await using (IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithDefaultApiTimeout(TimeSpan.FromSeconds(60))
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken))
        {
            consumer.Subscribe(topic);
            ConsumeResult<string, string> first = await ConsumeNextAsync(consumer, TimeSpan.FromSeconds(60), cancellationToken);
            await Assert.That(first.Value).IsEqualTo("first");

            Task commit;
            try
            {
                int handshakesBeforeFault = handshakes.Handshakes;
                await kafka.AddResetPeerAsync(ToxiproxyLane.Consumer, cancellationToken);
                commit = consumer
                    .CommitAsync([new TopicPartitionOffset(topic, 0, first.Offset + 1)], cancellationToken)
                    .AsTask();

                // The outage outlasts a handful of quick retries but is far shorter than the API
                // timeout, so a commit that uses its budget rides it out. A handshake after the
                // injection proves the reset reached this client's connections.
                await handshakes.WaitForHandshakeAfterAsync(handshakesBeforeFault, cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            }
            finally
            {
                await kafka.HealNetworkFaultsAsync(CancellationToken.None);
            }

            await commit;
        }

        // The committed offset is the proof: a new member of the group resumes after "first".
        await using IKafkaConsumer<string, string> successor = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        successor.Subscribe(topic);

        ConsumeResult<string, string> resumed = await ConsumeNextAsync(successor, TimeSpan.FromSeconds(90), cancellationToken);
        await Assert.That(resumed.Value).IsEqualTo("second");
    }

    [Test]
    public async Task Fetch_ConnectionCutMidResponse_MakesProgressAfterHealWithoutLossOrRedelivery()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();

        // A few small records first, so every connection the consumer needs is open before the
        // fault and a later handshake can only mean a connection was cut.
        const int WarmupCount = 5;
        const int LargeCount = 200;
        const int RecordCount = WarmupCount + LargeCount;
        await SeedAsync(
            topic,
            Enumerable.Range(0, WarmupCount).Select(static i => $"warmup-{i}").ToArray(),
            cancellationToken);

        using var handshakes = new ConnectionHandshakeObserver();
        using ILoggerFactory loggerFactory = handshakes.CreateLoggerFactory();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId($"network-fault-fetch-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var offsets = new List<long>(RecordCount);
        while (offsets.Count < WarmupCount)
        {
            ConsumeResult<string, string> result = await ConsumeNextAsync(consumer, TimeSpan.FromSeconds(60), cancellationToken);
            offsets.Add(result.Offset);
        }

        try
        {
            int handshakesBeforeFault = handshakes.Handshakes;
            await kafka.AddLimitDataAsync(ToxiproxyLane.Consumer, bytes: 32 * 1024, cancellationToken);

            // 200 records of 4 KB: far more than the 32 KB a connection may carry while the fault
            // is active, so a fetch response that holds them is cut part way through a frame.
            string payload = new string('x', 4_096);
            await SeedAsync(
                topic,
                Enumerable.Range(0, LargeCount).Select(i => $"{i}:{payload}").ToArray(),
                cancellationToken);

            // Poll into the fault until the client has had to reconnect: a response was cut
            // mid-frame. Records that fit under the limit may still arrive meanwhile.
            Task reconnected = handshakes.WaitForHandshakeAfterAsync(handshakesBeforeFault, cancellationToken);
            while (!reconnected.IsCompleted)
            {
                ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), cancellationToken);
                if (result is not null)
                {
                    offsets.Add(result.Value.Offset);
                }
            }

            await reconnected;
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        // Progress, not just the absence of an exception: a truncated response must not leave
        // the fetch position stuck. Every record arrives on the same consumer instance.
        while (offsets.Count < RecordCount)
        {
            ConsumeResult<string, string> result = await ConsumeNextAsync(consumer, TimeSpan.FromSeconds(90), cancellationToken);
            offsets.Add(result.Offset);
        }

        // No rebalance and no seek happened, so at-least-once allows no redelivery here: the
        // offsets are exactly 0..n-1, in order. A gap is loss; a repeat is a partly delivered
        // response that was fetched again.
        string expected = string.Join(',', Enumerable.Range(0, RecordCount));
        await Assert.That(string.Join(',', offsets)).IsEqualTo(expected);
    }

    [Test]
    public async Task Fetch_WithoutPrefetching_RecoveredDisconnectIsNotLoggedAtError()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        await SeedAsync(topic, ["first"], cancellationToken);

        var fetchFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var logs = new CapturingLoggerProvider(entry =>
        {
            if (IsFetchFailure(entry))
            {
                fetchFailed.TrySetResult();
            }
        });
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken);
        consumer.Assign(new TopicPartition(topic, 0));

        ConsumeResult<string, string> first = await ConsumeNextAsync(consumer, TimeSpan.FromSeconds(60), cancellationToken);
        await Assert.That(first.Value).IsEqualTo("first");

        Task<ConsumeResult<string, string>> second = ConsumeNextAsync(consumer, TimeSpan.FromSeconds(90), cancellationToken);
        try
        {
            await kafka.DisableLaneAsync(ToxiproxyLane.Consumer, cancellationToken);
            await fetchFailed.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }

        await SeedAsync(topic, ["second"], cancellationToken);
        await Assert.That((await second).Value).IsEqualTo("second");

        // The outage may outlast several attempts, so later failures may warn.
        LogLevel[] levels = logs.Entries.Where(IsFetchFailure).Select(static entry => entry.LogLevel).ToArray();
        await Assert.That(levels[0]).IsEqualTo(LogLevel.Information);
        await Assert.That(levels).DoesNotContain(LogLevel.Error);

        static bool IsFetchFailure(CapturedLogEntry entry)
        {
            return entry.Message.StartsWith("Failed to fetch from broker", StringComparison.Ordinal);
        }
    }

    [Test]
    public async Task CloseAsync_CoordinatorResponsesBlackHoled_StillLeavesSoASuccessorNeedNotWaitOutTheSession()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"network-fault-close-{Guid.NewGuid():N}";
        await SeedAsync(topic, ["first", "second"], cancellationToken);
        var closeBudget = TimeSpan.FromSeconds(6);

        IKafkaConsumer<string, string> closing = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Auto)
            .WithAutoCommitInterval(TimeSpan.FromMinutes(10))
            .WithAutoOffsetStore(false)
            .WithDefaultApiTimeout(closeBudget)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        try
        {
            closing.Subscribe(topic);
            ConsumeResult<string, string> first = await ConsumeNextAsync(closing, TimeSpan.FromSeconds(60), cancellationToken);
            await Assert.That(first.Value).IsEqualTo("first");
            // A stored offset gives close a final commit to make.
            closing.StoreOffset(first);

            TimeSpan closeElapsed;
            try
            {
                // Requests still reach the broker but no response comes back, so the commit waits
                // for an answer the request timeout (30 s) would only end long after the budget.
                await kafka.AddTimeoutAsync(ToxiproxyLane.Consumer, cancellationToken);
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    await closing.CloseAsync(cancellationToken);
                }
                catch (KafkaTimeoutException)
                {
                    // The leave's response is black-holed too, so close may run out its budget.
                }

                closeElapsed = stopwatch.Elapsed;
            }
            finally
            {
                await kafka.HealNetworkFaultsAsync(CancellationToken.None);
            }

            await Assert.That(closeElapsed).IsLessThan(closeBudget + TimeSpan.FromSeconds(5));
        }
        finally
        {
            await closing.DisposeAsync();
        }

        // The commit stopped with part of the budget left and the leave was sent in it, so the
        // broker already removed the member. Otherwise the successor would get the partition
        // only once the closed member's 45 s session timed out.
        var successorStarted = Stopwatch.StartNew();
        await using IKafkaConsumer<string, string> successor = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        successor.Subscribe(topic);

        ConsumeResult<string, string> taken = await ConsumeNextAsync(successor, TimeSpan.FromSeconds(60), cancellationToken);
        await Assert.That(successorStarted.Elapsed).IsLessThan(TimeSpan.FromSeconds(25));
        await Assert.That(taken.Value).IsNotNull();
    }

    [Test]
    public async Task RunPartitionedAsync_PeriodicCommitAfterTheMemberExpired_RejoinsInsteadOfFaulting()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"network-fault-partitioned-{Guid.NewGuid():N}";
        await kafka.UseShortGroupSessionAsync(groupId, cancellationToken);
        await SeedAsync(topic, ["first"], cancellationToken);

        var listener = new LossRecordingListener();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopRun = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task run = consumer.RunPartitionedAsync(
            async (_, message, handlerCancellation) =>
            {
                if (message.Value == "first" && firstStarted.TrySetResult())
                {
                    await releaseFirst.Task.WaitAsync(handlerCancellation);
                }

                if (message.Value == "second")
                {
                    secondProcessed.TrySetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(200)
            },
            stopRun.Token).AsTask();

        try
        {
            await firstStarted.Task.WaitAsync(cancellationToken);

            // The record completes inside the outage, so a periodic commit is pending when the
            // connection returns, and the broker has expired the member before it can arrive.
            await kafka.ExpireConsumerMemberAsync(cancellationToken, () => releaseFirst.SetResult());

            await listener.Lost.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

            // A run that survived the fence rejoins and keeps processing new records.
            await SeedAsync(topic, ["second"], cancellationToken);
            await secondProcessed.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            await Assert.That(run.IsCompleted).IsFalse();
        }
        finally
        {
            await stopRun.CancelAsync();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Test]
    public async Task ConsumeAsync_AutoCommitAfterTheMemberExpired_KeepsConsumingAfterRejoin()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"network-fault-autocommit-{Guid.NewGuid():N}";
        await kafka.UseShortGroupSessionAsync(groupId, cancellationToken);
        await SeedAsync(topic, ["first"], cancellationToken);

        var listener = new LossRecordingListener();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Auto)
            .WithAutoCommitInterval(TimeSpan.FromMilliseconds(200))
            .WithRebalanceListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var firstReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopConsuming = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var consuming = Task.Run(async () =>
        {
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(stopConsuming.Token))
            {
                if (record.Value == "first")
                {
                    firstReceived.TrySetResult();
                }
                else if (record.Value == "second")
                {
                    secondReceived.TrySetResult();
                }
            }
        }, CancellationToken.None);

        try
        {
            await firstReceived.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

            // Auto-commits fire throughout the outage and right after it, racing the heartbeat
            // that discovers the expired membership.
            await kafka.ExpireConsumerMemberAsync(cancellationToken);
            await listener.Lost.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

            await SeedAsync(topic, ["second"], cancellationToken);
            await secondReceived.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            await Assert.That(consuming.IsCompleted).IsFalse();
        }
        finally
        {
            await stopConsuming.CancelAsync();
            try
            {
                await consuming;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Test]
    public async Task CommitAsync_AfterTheMemberExpired_ThrowsNonRetriableGroupExceptionThenCommitsAfterPoll()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"network-fault-expired-commit-{Guid.NewGuid():N}";
        await kafka.UseShortGroupSessionAsync(groupId, cancellationToken);
        await SeedAsync(topic, ["first", "second"], cancellationToken);

        var listener = new LossRecordingListener();
        await using (IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken))
        {
            consumer.Subscribe(topic);
            ConsumeResult<string, string> first = await ConsumeNextAsync(consumer, TimeSpan.FromSeconds(60), cancellationToken);
            await Assert.That(first.Value).IsEqualTo("first");

            await kafka.ExpireConsumerMemberAsync(cancellationToken);
            // A heartbeat discovers the expiry and gives the partitions up at once; the consumer
            // reports the loss in its next read.
            await TestWait.WaitForConditionAsync(
                () => ConsumerInternals.CoordinatorAssignment(consumer).Count == 0,
                TimeSpan.FromSeconds(60),
                description: "a heartbeat to discover the expired membership");

            // The documented contract: a commit outside an active membership is refused with a
            // non-retriable GroupException, never committed under the expired membership and
            // never surfaced as a transport or timeout error.
            GroupException? rejected = await Assert.ThrowsAsync<GroupException>(async () => await consumer.CommitAsync(
                [new TopicPartitionOffset(topic, 0, first.Offset + 1)],
                cancellationToken));
            await Assert.That(rejected!.IsRetriable).IsFalse();
            await Assert.That(rejected.ErrorCode is ErrorCode.FencedMemberEpoch
                or ErrorCode.UnknownMemberId
                or ErrorCode.StaleMemberEpoch).IsTrue();

            // Polling reports the loss and rejoins. Nothing was committed, so the group resumes from the start.
            ConsumeResult<string, string> redelivered = await ConsumeNextAsync(consumer, TimeSpan.FromSeconds(60), cancellationToken);
            await Assert.That(listener.Lost.Task.IsCompleted).IsTrue();
            await Assert.That(redelivered.Value).IsEqualTo("first");
            await consumer.CommitAsync(
                [new TopicPartitionOffset(topic, 0, redelivered.Offset + 1)],
                cancellationToken);
        }

        await using IKafkaConsumer<string, string> successor = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        successor.Subscribe(topic);

        ConsumeResult<string, string> resumed = await ConsumeNextAsync(successor, TimeSpan.FromSeconds(90), cancellationToken);
        await Assert.That(resumed.Value).IsEqualTo("second");
    }

    [Test]
    [Arguments(PartitionCommitPolicy.CommitCompletedOnRevoke)]
    [Arguments(PartitionCommitPolicy.UserManaged)]
    public async Task RunPartitionedAsync_MemberExpiredWithCompletedWorkUncommitted_RejoinsInsteadOfFaulting(
        PartitionCommitPolicy commitPolicy)
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"network-fault-partitioned-{commitPolicy}-{Guid.NewGuid():N}";
        await kafka.UseShortGroupSessionAsync(groupId, cancellationToken);
        await SeedAsync(topic, ["first"], cancellationToken);

        var listener = new LossRecordingListener();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.ConsumerBootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var firstProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopRun = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task run = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                if (message.Value == "first")
                {
                    firstProcessed.TrySetResult();
                }
                else if (message.Value == "second")
                {
                    secondProcessed.TrySetResult();
                }

                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions { CommitPolicy = commitPolicy },
            stopRun.Token).AsTask();

        try
        {
            await firstProcessed.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

            // The lost partition stops without the revoke commit, and the reassigned lane starts
            // from scratch; neither path may fault the run.
            await kafka.ExpireConsumerMemberAsync(cancellationToken);
            await listener.Lost.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

            await SeedAsync(topic, ["second"], cancellationToken);
            await secondProcessed.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            await Assert.That(run.IsCompleted).IsFalse();
        }
        finally
        {
            await stopRun.CancelAsync();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private sealed class LossRecordingListener : IRebalanceListener
    {
        public TaskCompletionSource Lost
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnPartitionsAssignedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            Lost.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<ConsumeResult<string, string>> ConsumeNextAsync(
        IKafkaConsumer<string, string> consumer,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(timeout, cancellationToken);
        if (result is null)
        {
            throw new TimeoutException($"No record was consumed within {timeout}.");
        }

        return result.Value;
    }

    private async Task SeedAsync(string topic, IReadOnlyList<string> values, CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        foreach (string value in values)
        {
            _ = await producer.ProduceAsync(topic, "key", value, cancellationToken);
        }
    }
}
