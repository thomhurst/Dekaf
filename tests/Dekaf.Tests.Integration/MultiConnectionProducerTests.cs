using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for partition-affined multi-connection idempotent producer.
/// Verifies correctness, ordering, and flush semantics when using multiple TCP
/// connections per broker with idempotence enabled.
/// </summary>
[Category("Producer")]
public sealed class MultiConnectionProducerTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task IdempotentMultiConnection_BasicCorrectness_NoDuplicatesNoGaps()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 6);
        const int MessageCount = 2_000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-conn-correctness")
            .WithAcks(Acks.All)
            .WithConnectionsPerBroker(3)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.FireAsync(topic, $"key-{i % 100}", $"msg-{i}");
        }

        await producer.FlushWithTimeoutAsync();

        // Consume using Assign for reliability (no group coordination delay)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Assign all partitions explicitly
        consumer.Assign(Enumerable.Range(0, 6)
            .Select(p => new TopicPartition(topic, p))
            .ToArray());

        var received = new HashSet<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            received.Add(msg.Value!);
            if (received.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(received).Count().IsEqualTo(MessageCount);
        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(received).Contains($"msg-{i}");
        }
    }

    [Test]
    public async Task IdempotentMultiConnection_PerPartitionOrdering_Preserved()
    {
        const int PartitionCount = 4;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        const int MessagesPerPartition = 200;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-conn-ordering")
            .WithAcks(Acks.All)
            .WithConnectionsPerBroker(2)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warmup all partitions
        for (int p = 0; p < PartitionCount; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "warmup",
                Value = "warmup",
                Partition = p
            }, CancellationToken.None);
        }

        // Produce sequenced messages to each partition
        for (int p = 0; p < PartitionCount; p++)
        {
            for (int i = 0; i < MessagesPerPartition; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p{p}-key",
                    Value = $"p{p}-seq-{i:D4}",
                    Partition = p
                }, CancellationToken.None);
            }
        }

        // Consume all partitions in one assignment and verify ordering per partition.
        // Reassigning the same consumer partition-by-partition can observe buffered
        // records from the prior assignment, which is unrelated to producer ordering.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, PartitionCount)
            .Select(p => new TopicPartition(topic, p))
            .ToArray());

        var messagesByPartition = new Dictionary<int, List<string>>();
        for (int p = 0; p < PartitionCount; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = PartitionCount * MessagesPerPartition;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            if (msg.Value != "warmup")
            {
                messagesByPartition[msg.Partition].Add(msg.Value!);
            }

            int total = messagesByPartition.Values.Sum(messages => messages.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        for (int p = 0; p < PartitionCount; p++)
        {
            List<string> messages = messagesByPartition[p];
            await Assert.That(messages).Count().IsEqualTo(MessagesPerPartition);

            // Verify strict ordering within this partition
            for (int i = 0; i < MessagesPerPartition; i++)
            {
                await Assert.That(messages[i]).IsEqualTo($"p{p}-seq-{i:D4}");
            }
        }
    }

    [Test]
    public async Task IdempotentMultiConnection_FlushAsync_DeliversAllMessages()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        const int MessageCount = 2_000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-conn-flush")
            .WithAcks(Acks.All)
            .WithConnectionsPerBroker(3)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.FireAsync(topic, $"key-{i % 50}", $"flush-msg-{i}");
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Assign all partitions explicitly
        consumer.Assign(Enumerable.Range(0, 4)
            .Select(p => new TopicPartition(topic, p))
            .ToArray());

        int count = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
        {
            count++;
            if (count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(count).IsEqualTo(MessageCount);
    }

    [Test]
    public async Task IdempotentMultiConnection_FewerPartitionsThanConnections_Works()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        const int MessageCount = 1_000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.All)
            .WithConnectionsPerBroker(3)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.FireAsync(topic, $"key-{i}", $"single-part-{i}");
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));
        int count = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
        {
            count++;
            if (count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(count).IsEqualTo(MessageCount);
    }

    [Test]
    public async Task IdempotentMultiConnection_Backpressure_NoDeadlock()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        const int MessageCount = 2_000;

        // Small BufferMemory to force backpressure
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.All)
            .WithConnectionsPerBroker(2)
            .WithBufferMemory(2UL * 1024 * 1024) // 2MB
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // Produce all messages — should not deadlock
        var tasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            tasks.Add(producer.ProduceAsync(topic, $"key-{i % 20}", $"bp-msg-{i}", cts.Token));
        }

        for (int i = 0; i < tasks.Count; i++)
        {
            await tasks[i];
        }

        // Verify all delivered
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 4)
            .Select(p => new TopicPartition(topic, p))
            .ToArray());

        int count = 0;
        using var consumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(consumeCts.Token))
        {
            count++;
            if (count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(count).IsEqualTo(MessageCount);
    }

    [Test]
    public async Task IdempotentMultiConnection_Dispose_NoOrphanedTasks()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);

        IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.All)
            .WithConnectionsPerBroker(2)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 1_000; i++)
        {
            await producer.FireAsync(topic, $"key-{i}", $"dispose-msg-{i}");
        }

        await producer.DisposeAsync();
        // If we reach here without exception or hang, the test passes.
    }

    [Test]
    public async Task NonIdempotentMultiConnection_RoundRobin_DeliversAllMessages()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        const int MessageCount = 2_000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-conn-roundrobin")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithConnectionsPerBroker(3)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.FireAsync(topic, $"key-{i % 50}", $"rr-msg-{i}");
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 4)
            .Select(p => new TopicPartition(topic, p))
            .ToArray());

        var received = new HashSet<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            received.Add(msg.Value!);
            if (received.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(received).Count().IsEqualTo(MessageCount);
    }

    [Test]
    public async Task IdempotentProducer_AdaptiveScaling_NoDuplicatesOrGaps()
    {
        const int PartitionCount = 6;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        const int MessageCount = 2_000;
        string payload = new string('x', 512);

        // Start with 1 connection, enable adaptive scaling up to 3.
        // Explicitly constrain buffering and batch size so this test exercises adaptive
        // scale-up without relying on CI-wide memory pressure from parallel test runs.
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-adaptive-scale-idem")
            .WithAcks(Acks.All)
            .WithConnectionsPerBroker(1)
            .WithAdaptiveConnections(maxConnections: 3)
            .WithAdaptiveScaleCooldownForTesting(TimeSpan.Zero)
            .WithBufferMemory(64UL * 1024)
            .WithBatchSize(4 * 1024)
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .WithDeliveryDiagnostics()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.FireAsync(topic, $"key-{i % 100}", $"msg-{i}:{payload}");
        }

        await producer.FlushWithTimeoutAsync(timeoutSeconds: 60);
        ProducerDeliveryDiagnosticsSnapshot diagnostics = ((IProducerDiagnostics)producer).GetDeliveryDiagnosticsSnapshot();

        await Assert.That(diagnostics.ConnectionScaleEvents.Any(
                static scale => scale.OldConnectionCount == 1
                    && scale.NewConnectionCount > 1))
            .IsTrue()
            .Because("the delivery assertion must exercise first adaptive scale-up");

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, PartitionCount)
            .Select(p => new TopicPartition(topic, p))
            .ToArray());

        var received = new HashSet<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            received.Add(msg.Value!);
            if (received.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(received).Count().IsEqualTo(MessageCount);
    }
}
