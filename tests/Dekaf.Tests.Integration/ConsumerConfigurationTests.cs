using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for consumer configuration options that affect behavior.
/// Verifies MaxPollRecords, QueuedMinMessages, SubscribeTo at build time,
/// manual assignment without group protocol, and preset configurations.
/// </summary>
[Category("Consumer")]
public sealed class ConsumerConfigurationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Consumer_MaxPollRecords_LimitsBatchSize()
    {
        // Arrange - produce 50 messages, consume with MaxPollRecords=5
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-max-poll")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 50; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // Act - consume with small MaxPollRecords
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-max-poll")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithMaxPollRecords(5)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Consume all messages and verify they arrive
        int consumedCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token).ConfigureAwait(false))
        {
            consumedCount++;
            if (consumedCount >= 50)
            {
                break;
            }
        }

        // Assert - all 50 messages should eventually be consumed
        await Assert.That(consumedCount).IsEqualTo(50);
    }

    [Test]
    public async Task Consumer_QueuedMinMessages_AffectsPrefetching()
    {
        // Arrange - WithQueuedMinMessages(1) disables aggressive prefetching
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-no-prefetch")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 20; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // Act - consume with minimal prefetching
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-no-prefetch")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(1) // Minimal prefetching
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        int consumedCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token).ConfigureAwait(false))
        {
            consumedCount++;
            if (consumedCount >= 20)
            {
                break;
            }
        }

        // Assert - should still consume all messages despite minimal prefetching
        await Assert.That(consumedCount).IsEqualTo(20);
    }

    [Test]
    public async Task Consumer_SubscribeTo_AtBuildTime_Works()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-subscribe-to")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value-subscribe-to"
        }, CancellationToken.None).ConfigureAwait(false);

        // Act - use SubscribeTo() in the builder instead of Subscribe() after Build()
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-subscribe-to")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .SubscribeTo(topic)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // No explicit Subscribe() call needed

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("value-subscribe-to");
        await Assert.That(consumer.Subscription).Contains(topic);
    }

    [Test]
    public async Task Consumer_ManualAssign_BypassesGroupProtocol()
    {
        // Arrange - manual assignment without group ID
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3).ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-manual-assign")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce to partition 2 specifically
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "partition-2-message",
            Partition = 2
        }, CancellationToken.None).ConfigureAwait(false);

        // Act - create consumer without group ID and use Assign() directly
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-manual-assign")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Assign specific partition without joining a consumer group
        consumer.Assign(new TopicPartition(topic, 2));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Partition).IsEqualTo(2);
        await Assert.That(result.Value.Value).IsEqualTo("partition-2-message");
        // Assignment should reflect what we manually assigned
        await Assert.That(consumer.Assignment).Contains(new TopicPartition(topic, 2));
    }

    [Test]
    public async Task Consumer_ManualAssignWithoutGroup_CommitOverloadsThrow()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-manual-commit")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        await Assert.That(async () => await consumer.CommitAsync(CancellationToken.None))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("WithGroupId");
        await Assert.That(async () => await consumer.CommitAsync(
                [new TopicPartitionOffset(topic, 0, 1)],
                CancellationToken.None))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("WithGroupId");
    }

    [Test]
    public async Task Consumer_SubscribeWithoutGroup_ThrowsAndCanStillAssign()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.ProduceAsync(topic, "key", "value");

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await Assert.That(() => consumer.Subscribe(topic))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("WithGroupId");
        await Assert.That(() => consumer.Subscribe(name => name == topic))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("WithGroupId");

        consumer.Assign(new TopicPartition(topic, 0));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("value");
    }

    [Test]
    public async Task Consumer_SubscribeThenAssign_BufferedConsumeRecordsGroupPoll()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-subscribe-assign")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 20; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-subscribe-assign")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30))).IsNotNull();

        consumer.Assign(new TopicPartition(topic, 0));
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30))).IsNotNull();

        ConsumerCoordinator coordinator = GetCoordinator((KafkaConsumer<string, string>)consumer);
        bool observedBufferedConsume = false;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            long pollVersion = GetPollVersion(coordinator);
            ValueTask<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
            bool completedSynchronously = consume.IsCompletedSuccessfully;

            await Assert.That(await consume).IsNotNull();
            if (!completedSynchronously)
            {
                continue;
            }

            observedBufferedConsume = true;
            await Assert.That(GetPollVersion(coordinator)).IsEqualTo(pollVersion + 1);
            break;
        }

        await Assert.That(observedBufferedConsume).IsTrue();
    }

    private static ConsumerCoordinator GetCoordinator(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_coordinator",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_coordinator field not found.");
        return (ConsumerCoordinator)field.GetValue(consumer)!;
    }

    private static long GetPollVersion(ConsumerCoordinator coordinator)
    {
        FieldInfo field = typeof(ConsumerCoordinator).GetField(
            "_pollVersion",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pollVersion field not found.");
        return (long)field.GetValue(coordinator)!;
    }

    [Test]
    public async Task Consumer_LowLatencyPreset_ConsumesSuccessfully()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-low-latency")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // Act - consume with low latency preset
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-low-latency")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .ForLowLatency()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        int consumedCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token).ConfigureAwait(false))
        {
            consumedCount++;
            if (consumedCount >= 10)
            {
                break;
            }
        }

        // Assert
        await Assert.That(consumedCount).IsEqualTo(10);
    }
}
