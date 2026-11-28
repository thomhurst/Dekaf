using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

[Category("ShareConsumer")]
[SupportsKafka(420)]
[NotInParallel("ShareConsumerKafka42")]
public sealed class ShareConsumerSubscriptionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task ReplacementSubscription_ReleasesOverflowWithoutRedeliveringAcceptedRecords()
    {
        var topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        var additional = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        var group = $"share-overflow-{Guid.NewGuid():N}";
        await using var admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var producer = await Kafka.CreateProducer<int, byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMinutes(1)).BuildAsync();
        for (var index = 0; index < 128; index++)
        {
            await producer.FireAsync(new ProducerMessage<int, byte[]>
            {
                Topic = topic,
                Partition = index % 2,
                Key = index,
                Value = [(byte)index]
            });
        }

        await producer.FlushAsync(timeout.Token);
        await using var consumer = await Kafka.CreateShareConsumer<int, ReadOnlyMemory<byte>>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithValueDeserializer(Serializers.RawBytes).WithMaxPollRecords(2)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).BuildAsync();
        consumer.Subscribe(topic);
        var received = new HashSet<int>();
        ShareConsumeResult<int, ReadOnlyMemory<byte>> first;
        await using (var poll = consumer.PollAsync(timeout.Token).GetAsyncEnumerator())
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            first = poll.Current;
            received.Add(first.Key);
            consumer.Acknowledge(first);
        }

        consumer.Subscribe(topic, additional);
        await foreach (var record in consumer.PollAsync(timeout.Token))
        {
            await Assert.That(received.Add(record.Key)).IsTrue();
            await Assert.That(record.Value.Span[0]).IsEqualTo((byte)record.Key);
            await Assert.That(() => consumer.Acknowledge(first, AcknowledgeType.Renew)).Throws<InvalidOperationException>();
            consumer.Acknowledge(record);
            if (received.Count == 128)
            {
                break;
            }
        }

        await Assert.That(received.Count).IsEqualTo(128);
        await consumer.CommitAsync(timeout.Token);
        await consumer.CloseAsync(timeout.Token);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task JoinedConsumer_ReplacementTopicBecomesConsumable(bool batch)
    {
        var first = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        var second = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        var group = $"share-subscription-{Guid.NewGuid():N}";
        await using var admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        await using var producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, first, count: 1);
        await ShareConsumerTestHelper.ProduceAsync(producer, second, count: 1);
        await using var consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).BuildAsync();
        consumer.Subscribe(first);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var records = consumer.PollAsync(timeout.Token).GetAsyncEnumerator();
        await using var batches = consumer.PollBatchesAsync(timeout.Token).GetAsyncEnumerator();
        foreach (var topic in new[] { first, second })
        {
            consumer.Subscribe(topic);
            if (batch)
            {
                await Assert.That(await batches.MoveNextAsync()).IsTrue();
                await Assert.That(batches.Current.TopicPartition.Topic).IsEqualTo(topic);
                foreach (var record in batches.Current)
                {
                    batches.Current.Acknowledge(record);
                }
            }
            else
            {
                await Assert.That(await records.MoveNextAsync()).IsTrue();
                await Assert.That(records.Current.Topic).IsEqualTo(topic);
                consumer.Acknowledge(records.Current);
            }

            await consumer.CommitAsync(timeout.Token);
        }

        await Assert.That(consumer.Assignment.All(partition => partition.Topic == second)).IsTrue();
        await consumer.CloseAsync(timeout.Token);
    }

    [Test]
    public async Task Unsubscribe_LeavesGroupWhileOpen_AndResubscribeRejoins()
    {
        var topic = await KafkaContainer.CreateTestTopicAsync();
        var group = $"share-unsubscribe-{Guid.NewGuid():N}";
        await using var admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        await using var consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();
        consumer.Subscribe(topic);
        await ShareConsumerTestHelper.PrimeShareConsumerAsync(consumer);
        var joined = await admin.DescribeShareGroupsAsync([group]);
        await Assert.That(joined[group].Members.Count).IsEqualTo(1);

        // The consumer stays open. Its member must leave, or the group never becomes empty.
        consumer.Unsubscribe();
        var left = await WaitForConditionAsync(
            async () => await admin.DescribeShareGroupsAsync([group]),
            groups => groups[group].Members.Count == 0,
            maxRetries: 12,
            initialDelayMs: 250,
            description: "unsubscribed member to leave the share group");
        await Assert.That(left[group].Members.Count).IsEqualTo(0);

        await using var producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 3);
        consumer.Subscribe(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var received = 0;
        await foreach (var record in consumer.PollAsync(timeout.Token))
        {
            consumer.Acknowledge(record);
            if (++received == 3)
            {
                break;
            }
        }

        await Assert.That(received).IsEqualTo(3);
        var rejoined = await admin.DescribeShareGroupsAsync([group]);
        await Assert.That(rejoined[group].Members.Count).IsEqualTo(1);
    }

    [Test]
    public async Task TopicCreatedAfterJoin_IsAssignedAndConsumed()
    {
        // The assignment names the new topic by ID before this consumer's metadata knows it: the
        // share consumer refreshes metadata at startup and on fetch errors, not for a subscribed
        // topic that does not exist yet, and the coordinator's warning below proves the unresolved
        // path ran.
        var topic = $"share-late-topic-{Guid.NewGuid():N}";
        var group = $"share-late-topic-{Guid.NewGuid():N}";
        using var logs = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Warning);
            builder.AddProvider(logs);
        });
        await using var admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        await using var consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithLoggerFactory(loggerFactory).SubscribeTo(topic).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var received = new List<string>();
        var poll = ConsumeAsync();

        // Join before the topic exists so its assignment arrives on a later heartbeat.
        while (!await HasMemberAsync())
        {
            await Task.Delay(100, timeout.Token);
        }

        await KafkaContainer.CreateTopicAsync(topic);
        await using var producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 5);

        await poll;
        await Assert.That(received.Count).IsEqualTo(5);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition(topic, 0))).IsTrue();
        await Assert.That(logs.Entries.Any(static entry =>
            entry.Message.StartsWith("ShareGroupHeartbeat: unknown topic ID", StringComparison.Ordinal))).IsTrue();

        async Task<bool> HasMemberAsync()
        {
            try
            {
                var groups = await admin.DescribeShareGroupsAsync([group], timeout.Token);
                return groups.TryGetValue(group, out var description) && description.Members.Count > 0;
            }
            catch (GroupException ex) when (ex.ErrorCode == ErrorCode.GroupIdNotFound)
            {
                return false;
            }
        }

        async Task ConsumeAsync()
        {
            await foreach (var record in consumer.PollAsync(timeout.Token))
            {
                received.Add(record.Value);
                if (received.Count == 5)
                {
                    return;
                }
            }
        }
    }

    [Test]
    public async Task MissingTopic_MemberStaysJoinedPastJoinDeadline_AndConsumesOnceCreated()
    {
        // A member with no partitions is live: polls must idle, not fail with a join timeout,
        // while the subscribed topic does not exist yet (e.g. a host starting before its topics).
        var topic = $"share-missing-topic-{Guid.NewGuid():N}";
        var group = $"share-missing-topic-{Guid.NewGuid():N}";
        // Share groups take their session timeout from the broker; the client value is only
        // the join deadline, so a short one keeps this test fast.
        const int joinDeadlineMs = 3_000;
        await using var admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        await using var consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithSessionTimeoutMs(joinDeadlineMs).SubscribeTo(topic).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var received = new List<string>();
        var poll = ConsumeAsync();

        // Idle through several join deadlines; a join timeout would complete the poll.
        var idle = Task.Delay(TimeSpan.FromMilliseconds(joinDeadlineMs * 3), timeout.Token);
        if (await Task.WhenAny(poll, idle) == poll)
        {
            await poll;
        }

        var status = ((IKafkaClientStatusProvider)consumer).GetStatus().ConsumerGroup!;
        await Assert.That(status.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(status.GenerationOrMemberEpoch).IsGreaterThan(0);
        await Assert.That(status.Assignment.Count).IsEqualTo(0);

        await KafkaContainer.CreateTopicAsync(topic);
        await using var producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 5);

        await poll;
        await Assert.That(received.Count).IsEqualTo(5);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition(topic, 0))).IsTrue();

        async Task ConsumeAsync()
        {
            await foreach (var record in consumer.PollAsync(timeout.Token))
            {
                received.Add(record.Value);
                if (received.Count == 5)
                {
                    return;
                }
            }
        }
    }
}
