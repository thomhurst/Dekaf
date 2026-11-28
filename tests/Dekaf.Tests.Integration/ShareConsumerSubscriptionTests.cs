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
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string additional = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-overflow-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using IKafkaProducer<int, byte[]> producer = await Kafka.CreateProducer<int, byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMinutes(1)).BuildAsync();
        for (int index = 0; index < 128; index++)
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
        await using IKafkaShareConsumer<int, ReadOnlyMemory<byte>> consumer = await Kafka.CreateShareConsumer<int, ReadOnlyMemory<byte>>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithValueDeserializer(Serializers.RawBytes).WithMaxPollRecords(2)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).BuildAsync();
        consumer.Subscribe(topic);
        var received = new HashSet<int>();
        ShareConsumeResult<int, ReadOnlyMemory<byte>> first;
        await using (IAsyncEnumerator<ShareConsumeResult<int, ReadOnlyMemory<byte>>> poll = consumer.PollAsync(timeout.Token).GetAsyncEnumerator())
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            first = poll.Current;
            received.Add(first.Key);
            consumer.Acknowledge(first);
        }

        consumer.Subscribe(topic, additional);
        await foreach (ShareConsumeResult<int, ReadOnlyMemory<byte>> record in consumer.PollAsync(timeout.Token))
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
        string first = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string second = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-subscription-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, first, count: 1);
        await ShareConsumerTestHelper.ProduceAsync(producer, second, count: 1);
        await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).BuildAsync();
        consumer.Subscribe(first);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> records = consumer.PollAsync(timeout.Token).GetAsyncEnumerator();
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> batches = consumer.PollBatchesAsync(timeout.Token).GetAsyncEnumerator();
        foreach (string topic in new[] { first, second })
        {
            consumer.Subscribe(topic);
            if (batch)
            {
                await Assert.That(await batches.MoveNextAsync()).IsTrue();
                await Assert.That(batches.Current.TopicPartition.Topic).IsEqualTo(topic);
                foreach (ShareBatchRecord<string, string> record in batches.Current)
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
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"share-unsubscribe-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();
        consumer.Subscribe(topic);
        await ShareConsumerTestHelper.PrimeShareConsumerAsync(consumer);
        IReadOnlyDictionary<string, ShareGroupDescription> joined = await admin.DescribeShareGroupsAsync([group]);
        await Assert.That(joined[group].Members.Count).IsEqualTo(1);

        // The consumer stays open. Its member must leave, or the group never becomes empty.
        consumer.Unsubscribe();
        IReadOnlyDictionary<string, ShareGroupDescription> left = await WaitForConditionAsync(
            async () => await admin.DescribeShareGroupsAsync([group]),
            groups => groups[group].Members.Count == 0,
            maxRetries: 12,
            initialDelayMs: 250,
            description: "unsubscribed member to leave the share group");
        await Assert.That(left[group].Members.Count).IsEqualTo(0);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 3);
        consumer.Subscribe(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        int received = 0;
        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
        {
            consumer.Acknowledge(record);
            if (++received == 3)
            {
                break;
            }
        }

        await Assert.That(received).IsEqualTo(3);
        IReadOnlyDictionary<string, ShareGroupDescription> rejoined = await admin.DescribeShareGroupsAsync([group]);
        await Assert.That(rejoined[group].Members.Count).IsEqualTo(1);
    }

    [Test]
    public async Task TopicCreatedAfterJoin_IsAssignedAndConsumed()
    {
        // The assignment names the new topic by ID before this consumer's metadata knows it: the
        // share consumer refreshes metadata at startup and on fetch errors, not for a subscribed
        // topic that does not exist yet, and the coordinator's warning below proves the unresolved
        // path ran.
        string topic = $"share-late-topic-{Guid.NewGuid():N}";
        string group = $"share-late-topic-{Guid.NewGuid():N}";
        using var logs = new CapturingLoggerProvider();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Warning);
            builder.AddProvider(logs);
        });
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithLoggerFactory(loggerFactory).SubscribeTo(topic).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var received = new List<string>();
        Task poll = ConsumeAsync();

        // Join before the topic exists so its assignment arrives on a later heartbeat.
        while (!await HasMemberAsync())
        {
            await Task.Delay(100, timeout.Token);
        }

        await KafkaContainer.CreateTopicAsync(topic);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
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
                IReadOnlyDictionary<string, ShareGroupDescription> groups = await admin.DescribeShareGroupsAsync([group], timeout.Token);
                return groups.TryGetValue(group, out ShareGroupDescription? description) && description.Members.Count > 0;
            }
            catch (GroupException ex) when (ex.ErrorCode == ErrorCode.GroupIdNotFound)
            {
                return false;
            }
        }

        async Task ConsumeAsync()
        {
            await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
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
        string topic = $"share-missing-topic-{Guid.NewGuid():N}";
        string group = $"share-missing-topic-{Guid.NewGuid():N}";
        // Share groups take their session timeout from the broker; the client value is only
        // the join deadline, so a short one keeps this test fast.
        const int joinDeadlineMs = 3_000;
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [new ConfigResource { Type = ConfigResourceType.Group, Name = group }] =
                [ConfigAlter.Set("share.auto.offset.reset", "earliest")]
        });
        await using IKafkaShareConsumer<string, string> consumer = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithSessionTimeoutMs(joinDeadlineMs).SubscribeTo(topic).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var received = new List<string>();
        Task poll = ConsumeAsync();

        // Idle through several join deadlines; a join timeout would complete the poll.
        var idle = Task.Delay(TimeSpan.FromMilliseconds(joinDeadlineMs * 3), timeout.Token);
        if (await Task.WhenAny(poll, idle) == poll)
        {
            await poll;
        }

        ConsumerGroupStatus status = ((IKafkaClientStatusProvider)consumer).GetStatus().ConsumerGroup!;
        await Assert.That(status.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(status.GenerationOrMemberEpoch).IsGreaterThan(0);
        await Assert.That(status.Assignment.Count).IsEqualTo(0);

        await KafkaContainer.CreateTopicAsync(topic);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await ShareConsumerTestHelper.ProduceAsync(producer, topic, count: 5);

        await poll;
        await Assert.That(received.Count).IsEqualTo(5);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition(topic, 0))).IsTrue();

        async Task ConsumeAsync()
        {
            await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(timeout.Token))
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
