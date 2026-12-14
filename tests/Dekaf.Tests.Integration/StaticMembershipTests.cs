using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for static consumer group membership (group.instance.id).
/// Static membership allows consumers to rejoin a group without triggering a rebalance,
/// as long as they rejoin within the session timeout using the same group.instance.id.
/// </summary>
[Category("ConsumerGroup")]
public sealed class StaticMembershipTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task StaticMember_RetainsPartitionAssignment_AfterRestart()
    {
        // Arrange - create a topic with multiple partitions for meaningful assignment
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        string groupId = $"static-retain-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages to all partitions
        for (int p = 0; p < 4; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{p}",
                Value = $"value-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // First consumer with static membership - record the partition assignment
        HashSet<int> firstAssignment;
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer-1")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            // Consume messages to trigger assignment and stabilize
            var messages = new List<ConsumeResult<string, string>>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                messages.Add(msg);
                if (messages.Count >= 4)
                {
                    break;
                }
            }

            firstAssignment = consumer1.Assignment.ToArray().Select(tp => tp.Partition).ToHashSet();
            await Assert.That(firstAssignment).Count().IsGreaterThanOrEqualTo(1);

            // Commit offsets so consumer2 doesn't re-consume
            await consumer1.CommitAsync();
        }

        // Produce more messages for the second consumer
        for (int p = 0; p < 4; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key2-{p}",
                Value = $"value2-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Second consumer with same group.instance.id should get the same partitions
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer-2")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        // Consume messages to trigger assignment and stabilize (matching the first consumer's pattern)
        var messages2 = new List<ConsumeResult<string, string>>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer2.ConsumeAsync(cts2.Token))
        {
            messages2.Add(msg);
            if (messages2.Count >= 4)
            {
                break;
            }
        }

        await Assert.That(messages2).Count().IsGreaterThanOrEqualTo(1);

        var secondAssignment = consumer2.Assignment.ToArray().Select(tp => tp.Partition).ToHashSet();

        // Assert - the second consumer should get the same partitions as the first
        await Assert.That(secondAssignment).IsEquivalentTo(firstAssignment, EqualityComparer<int>.Default);
    }

    [Test]
    public async Task StaticMember_RejoinWithinSessionTimeout_SkipsRebalance()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string groupId = $"static-skip-rebalance-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";
        var listener1 = new TrackingRebalanceListener();
        var listener2 = new TrackingRebalanceListener();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages
        for (int p = 0; p < 3; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{p}",
                Value = $"value-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // First consumer with static membership and long session timeout
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer-1")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(listener1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConsumeResult<string, string>? result = await consumer1.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
            await Assert.That(result).IsNotNull();

            // The first consumer should have been assigned partitions
            await Assert.That(listener1.AssignedCallCount).IsGreaterThanOrEqualTo(1);

            await consumer1.CommitAsync();
        }

        // Produce more messages for the second consumer
        for (int p = 0; p < 3; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key2-{p}",
                Value = $"value2-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Rejoin quickly with the same instance ID (within the 30s session timeout)
        // Since this is a static member, the broker should recognize the instance ID
        // and skip the rebalance protocol
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer-2")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(listener2)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result2 = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token);
        await Assert.That(result2).IsNotNull();

        // The second consumer should have been assigned (at least 1 assignment call),
        // but the key property of static membership is that there was no revoke/rebalance
        // triggered for other members. With a single member, we verify assignment succeeds
        // and the revoked count stays at zero for the new consumer.
        await Assert.That(listener2.AssignedCallCount).IsGreaterThanOrEqualTo(1);
        await Assert.That(listener2.RevokedCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task StaticMember_TemporaryLeave_DoesNotRebalanceToDynamicMember()
    {
        // Arrange - static members leave with MemberEpoch=-2, so a graceful close keeps
        // their assignment warm for the same instance to rejoin.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"static-temporary-leave-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages
        for (int p = 0; p < 2; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{p}",
                Value = $"value-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Static member consumer with short session timeout
        await using (IKafkaConsumer<string, string> staticConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(6))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            staticConsumer.Subscribe(topic);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConsumeResult<string, string>? result = await staticConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
            await Assert.That(result).IsNotNull();
        }

        // A new dynamic consumer must not take over partitions retained for the static member.
        await using IKafkaConsumer<string, string> dynamicConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("dynamic-consumer")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromSeconds(10))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        dynamicConsumer.Subscribe(topic);

        // Produce more messages; a rebalance to the dynamic member would make these visible.
        for (int p = 0; p < 2; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key2-{p}",
                Value = $"value2-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        ConsumeResult<string, string>? result2 = await dynamicConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), cts2.Token);
        await Assert.That(result2).IsNull();
        await Assert.That(dynamicConsumer.Assignment.ToArray()).IsEmpty();
    }

    [Test]
    public async Task StaticMember_PermanentLeave_RebalancesToDynamicMember()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"static-permanent-leave-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        IKafkaConsumer<string, string> staticConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        try
        {
            staticConsumer.Subscribe(topic);
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "before-close",
                Value = "before-close",
                Partition = 0
            }, CancellationToken.None);

            using var joinCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConsumeResult<string, string>? initial = await staticConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), joinCts.Token);
            await Assert.That(initial).IsNotNull();

            await staticConsumer.CloseAsync(new ConsumerCloseOptions
            {
                GroupMembershipOperation = ConsumerGroupMembershipOperation.LeaveGroup
            });

            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "after-close",
                Value = "after-close",
                Partition = 1
            }, CancellationToken.None);

            await using IKafkaConsumer<string, string> dynamicConsumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("dynamic-consumer")
                .WithGroupId(groupId)
                .WithSessionTimeout(TimeSpan.FromSeconds(10))
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithOffsetCommitMode(OffsetCommitMode.Manual)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            dynamicConsumer.Subscribe(topic);
            using var consumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            ConsumeResult<string, string>? result = await dynamicConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), consumeCts.Token);

            await Assert.That(result).IsNotNull();
            await Assert.That(dynamicConsumer.Assignment.ToArray()).IsNotEmpty();
        }
        finally
        {
            await staticConsumer.DisposeAsync();
        }
    }

    [Test]
    public async Task DynamicMember_RemainInGroup_DoesNotTriggerImmediateRebalance()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"dynamic-remain-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        IKafkaConsumer<string, string> firstConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("dynamic-consumer-1")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        try
        {
            firstConsumer.Subscribe(topic);
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "before-close",
                Value = "before-close"
            }, CancellationToken.None);

            using var joinCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConsumeResult<string, string>? initial = await firstConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), joinCts.Token);
            await Assert.That(initial).IsNotNull();

            await firstConsumer.CloseAsync(new ConsumerCloseOptions
            {
                GroupMembershipOperation = ConsumerGroupMembershipOperation.RemainInGroup
            });

            await using IKafkaConsumer<string, string> secondConsumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("dynamic-consumer-2")
                .WithGroupId(groupId)
                .WithSessionTimeout(TimeSpan.FromSeconds(10))
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            secondConsumer.Subscribe(topic);
            using var consumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            ConsumeResult<string, string>? result = await secondConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), consumeCts.Token);

            await Assert.That(result).IsNull();
            await Assert.That(secondConsumer.Assignment.ToArray()).IsEmpty();
        }
        finally
        {
            await firstConsumer.DisposeAsync();
        }
    }

    [Test]
    public async Task StaticMember_DuplicateInstanceId_FencingBehavior()
    {
        // Tests that a second consumer with the same GroupInstanceId can take over
        // after the first consumer leaves. In KIP-848, the broker returns
        // UnreleasedInstanceId until the previous session is released, so we
        // dispose consumer1 before consumer2 joins to simulate a clean handoff.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"static-fencing-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages
        for (int p = 0; p < 2; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{p}",
                Value = $"value-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // First consumer with static membership - consume, then dispose so the same instance can rejoin.
        IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer-1")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer1.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer1.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(result).IsNotNull();

        // Dispose consumer1 with a temporary static leave.
        await consumer1.DisposeAsync();

        // Produce more messages for consumer2
        for (int p = 0; p < 2; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key2-{p}",
                Value = $"value2-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Second consumer with the same group.instance.id should rejoin successfully
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer-2")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result2 = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token);
        await Assert.That(result2).IsNotNull();

        // Consumer2 should have partitions assigned (it took over from consumer1)
        TopicPartition[] assignment = consumer2.Assignment.ToArray();
        await Assert.That(assignment).Count().IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task StaticMember_InstanceIdHeldByALiveMember_WarnsOnceNamingTheGroupAndInstanceId()
    {
        // Two live consumers with one group.instance.id: the broker refuses the second one's join
        // with UnreleasedInstanceId for as long as the first holds the id. The join's first refusal
        // is a Warning that names the group and the id; its retries stay at Debug (#4284).
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"static-unreleased-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Partition = 0
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> holder = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-holder")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();
        holder.Subscribe(topic);
        using var holderCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Assert.That(await holder.ConsumeOneAsync(TimeSpan.FromSeconds(30), holderCts.Token)).IsNotNull();

        var refusedThreeTimes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int debugRefusals = 0;
        using var logs = new CapturingLoggerProvider(entry =>
        {
            if (entry.LogLevel == LogLevel.Debug
                && entry.TryGetProperty("ErrorCode", out ErrorCode code)
                && code == ErrorCode.UnreleasedInstanceId
                && Interlocked.Increment(ref debugRefusals) == 2)
            {
                refusedThreeTimes.TrySetResult();
            }
        });
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(logs);
        });

        await using IKafkaConsumer<string, string> duplicate = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-duplicate")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(loggerFactory).BuildAsync();
        duplicate.Subscribe(topic);
        using var duplicateCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ConsumeResult<string, string>?> joining = duplicate.ConsumeOneAsync(TimeSpan.FromSeconds(30), duplicateCts.Token).AsTask();

        await refusedThreeTimes.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await duplicateCts.CancelAsync();
        try
        {
            await joining;
        }
        catch (OperationCanceledException)
        {
        }

        int warnings = logs.Entries.Count(e => e.LogLevel == LogLevel.Warning
            && e.TryGetProperty("GroupId", out string? group) && group == groupId
            && e.TryGetProperty("GroupInstanceId", out string? instance) && instance == instanceId);
        await Assert.That(warnings).IsEqualTo(1);
    }

    [Test]
    public async Task StaticMember_MixedWithDynamic_InSameGroup()
    {
        // Arrange - mix static and dynamic members in the same consumer group
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        string groupId = $"static-mixed-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";
        var staticListener = new TrackingRebalanceListener();
        var dynamicListener = new TrackingRebalanceListener();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages to all partitions
        for (int p = 0; p < 4; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{p}",
                Value = $"value-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Static member consumer
        await using IKafkaConsumer<string, string> staticConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-consumer")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(10))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(staticListener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        staticConsumer.Subscribe(topic);

        // Wait for static consumer to get all partitions
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? msg1 = await staticConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts1.Token);
        await Assert.That(msg1).IsNotNull();

        // Static consumer should initially have all 4 partitions
        await Assert.That(staticConsumer.Assignment.ToArray()).Count().IsEqualTo(4);

        // Dynamic member consumer joins the same group
        await using IKafkaConsumer<string, string> dynamicConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("dynamic-consumer")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromSeconds(10))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(dynamicListener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        dynamicConsumer.Subscribe(topic);

        // Wait for rebalance to redistribute partitions. Both members read, as their consume loops
        // would: the static member releases partitions inside a read.
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task dynamicAssigned = ReadUntilAsync(
            dynamicConsumer,
            () => dynamicConsumer.Assignment.Count > 0,
            TimeSpan.FromSeconds(45),
            cts2.Token);
        await ReadUntilAsync(staticConsumer, dynamicAssigned, cts2.Token);

        // Both consumers should have been assigned at least 1 partition
        await Assert.That(staticListener.AssignedCallCount).IsGreaterThanOrEqualTo(1);
        await Assert.That(dynamicListener.AssignedCallCount).IsGreaterThanOrEqualTo(1);

        // Together they should cover all 4 partitions
        var staticPartitions = staticConsumer.Assignment.ToArray().Select(tp => tp.Partition).ToHashSet();
        var dynamicPartitions = dynamicConsumer.Assignment.ToArray().Select(tp => tp.Partition).ToHashSet();

        // Each consumer should have at least 1 partition after rebalance
        await Assert.That(staticPartitions).Count().IsGreaterThanOrEqualTo(1);
        await Assert.That(dynamicPartitions).Count().IsGreaterThanOrEqualTo(1);

        // Combined they should cover all 4 partitions
        var allPartitions = staticPartitions.Union(dynamicPartitions).OrderBy(p => p).ToList();
        int[] expectedPartitions = [0, 1, 2, 3];
        await Assert.That(allPartitions).IsEquivalentTo(expectedPartitions, EqualityComparer<int>.Default);
    }

    [Test]
    public async Task StaticMember_WithCooperativeRebalance_Works()
    {
        // Arrange - static membership with cooperative sticky rebalance strategy
        // CooperativeSticky is the default, so we just verify it works with static membership
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string groupId = $"static-coop-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";
        var listener = new TrackingRebalanceListener();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages to all partitions
        for (int p = 0; p < 3; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{p}",
                Value = $"value-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Static member with cooperative sticky (default strategy)
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-coop-consumer-1")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            // Consume all messages
            var messages = new List<ConsumeResult<string, string>>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                messages.Add(msg);
                if (messages.Count >= 3)
                {
                    break;
                }
            }

            await Assert.That(messages).Count().IsEqualTo(3);
            await Assert.That(listener.AssignedCallCount).IsGreaterThanOrEqualTo(1);

            // Record the assignment
            var assignment = consumer1.Assignment.ToArray().Select(tp => tp.Partition).OrderBy(p => p).ToList();
            await Assert.That(assignment).Count().IsEqualTo(3);

            await consumer1.CommitAsync();
        }

        // Produce more messages
        for (int p = 0; p < 3; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key2-{p}",
                Value = $"value2-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Rejoin with same static ID - cooperative sticky should preserve assignments
        var listener2 = new TrackingRebalanceListener();
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-coop-consumer-2")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(listener2)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        // Consume to verify it works
        var messages2 = new List<ConsumeResult<string, string>>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer2.ConsumeAsync(cts2.Token))
        {
            messages2.Add(msg);
            if (messages2.Count >= 3)
            {
                break;
            }
        }

        await Assert.That(messages2).Count().IsEqualTo(3);
        await Assert.That(listener2.AssignedCallCount).IsGreaterThanOrEqualTo(1);

        // Should still have all 3 partitions
        var assignment2 = consumer2.Assignment.ToArray().Select(tp => tp.Partition).OrderBy(p => p).ToList();
        int[] expectedPartitions = [0, 1, 2];
        await Assert.That(assignment2).IsEquivalentTo(expectedPartitions, EqualityComparer<int>.Default);
    }

    [Test]
    [Timeout(120_000)]
    public async Task StaticMember_RejoinsAfterMaxPollIntervalExpiry_RegainsItsPartitions(
        CancellationToken cancellationToken)
    {
        // Exceeding max.poll.interval makes a static member leave temporarily (epoch -2). Its
        // rejoin must use epoch 0: the broker treats another -2 as a further temporary leave,
        // so the member would stay out of the group with no partitions and no error.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"static-max-poll-rejoin-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        for (int p = 0; p < 2; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{p}",
                Value = $"value-{p}",
                Partition = p
            }, cancellationToken);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("static-max-poll-consumer")
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithMaxPollInterval(TimeSpan.FromSeconds(2))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(first).IsNotNull();
        await Assert.That(consumer.Assignment.Count).IsEqualTo(2);
        string? memberId = consumer.MemberId;

        // Stop polling until the max poll interval expires and the member gives up its partitions.
        // The consumer reports the loss in its next read; its coordinator gives them up now.
        await TestWait.WaitForConditionAsync(
            () => ConsumerInternals.CoordinatorAssignment(consumer).Count == 0,
            TimeSpan.FromSeconds(60),
            description: "the max poll interval to expire");

        // The next read reports the loss and rejoins. Nothing was committed, so the rejoined
        // member reads from the earliest offset again.
        ConsumeResult<string, string>? afterRejoin = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(afterRejoin).IsNotNull();
        await Assert.That(consumer.Assignment.Count).IsEqualTo(2);
        await Assert.That(consumer.MemberId).IsEqualTo(memberId);

        await using Admin.IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .Build();
        Admin.GroupDescription description = (await admin.DescribeConsumerGroupsAsync([groupId], cancellationToken))[groupId];
        Admin.MemberDescription member = description.Members.Single(m => m.GroupInstanceId == instanceId);
        await Assert.That(member.MemberId).IsEqualTo(memberId);
        await Assert.That(member.MemberEpoch).IsNotNull().And.IsGreaterThan(0);
    }

    /// <summary>
    /// Rebalance listener that tracks the number of times each callback is invoked.
    /// </summary>
    private sealed class TrackingRebalanceListener : IRebalanceListener
    {
        private int _assignedCount;
        private int _revokedCount;
        private int _lostCount;

        public int AssignedCallCount => _assignedCount;
        public int RevokedCallCount => _revokedCount;
        public int LostCallCount => _lostCount;

        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _assignedCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _revokedCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lostCount);
            return ValueTask.CompletedTask;
        }
    }
}
