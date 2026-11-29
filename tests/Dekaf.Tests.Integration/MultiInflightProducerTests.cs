using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for multiple in-flight produce requests.
/// Verifies per-partition ordering and complete delivery across producer modes.
/// </summary>
[Category("MultiInFlightProducer")]
public sealed class MultiInflightProducerTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task NonIdempotentMultiInflight_SinglePartition_OrderingPreserved()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 10_000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-non-idempotent-multi-inflight-single-partition")
            .WithIdempotence(false)
            .WithAcks(Acks.All)
            .WithBatchSize(256) // Force many concurrently submitted batches
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var deliveries = new Task<RecordMetadata>[MessageCount];
        for (int i = 0; i < MessageCount; i++)
        {
            deliveries[i] = producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "ordering-key",
                Value = $"msg-{i:D4}"
            }, CancellationToken.None).AsTask();
        }

        await Task.WhenAll(deliveries);
        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(MessageCount);

        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"msg-{i:D4}");
        }

        // Verify monotonically increasing offsets
        for (int i = 1; i < messages.Count; i++)
        {
            await Assert.That(messages[i].Offset).IsGreaterThan(messages[i - 1].Offset);
        }
    }

    // This validates client-side multi-partition pipelining, not shared-broker saturation.
    // Run alone so the test's 30-second broker retention does not trim early partitions.
    [Test, NotInParallel]
    public async Task MultiInflight_MultiPartition_PerPartitionOrderingPreserved()
    {
        const int PartitionCount = 8;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        const int MessagesPerPartition = 500;

        await using IKafkaProducer<int, string> producer = await Kafka.CreateProducer<int, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-inflight-multi-partition")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warm up all partitions to ensure the broker has fully initialized partition state.
        for (int p = 0; p < PartitionCount; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<int, string>
            {
                Topic = topic,
                Key = -1,
                Value = "warmup",
                Partition = p
            }, CancellationToken.None);
        }

        // Produce messages keyed by partition index
        for (int p = 0; p < PartitionCount; p++)
        {
            for (int i = 0; i < MessagesPerPartition; i++)
            {
                await producer.FireAsync(new ProducerMessage<int, string>
                {
                    Topic = topic,
                    Partition = p,
                    Key = p,
                    Value = $"p{p}-msg-{i:D4}"
                });
            }
        }

        await producer.FlushWithTimeoutAsync();

        // Consume each partition and verify ordering
        await using IKafkaConsumer<int, string> consumer = await Kafka.CreateConsumer<int, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        int totalExpected = PartitionCount * MessagesPerPartition + PartitionCount; // +warmup
        var partitions = Enumerable.Range(0, PartitionCount)
            .Select(p => new TopicPartition(topic, p))
            .ToList();
        consumer.Assign(partitions.ToArray());

        var byPartition = new Dictionary<int, List<ConsumeResult<int, string>>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        int totalConsumed = 0;

        await foreach (ConsumeResult<int, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            if (!byPartition.TryGetValue(msg.Partition, out List<ConsumeResult<int, string>>? list))
            {
                list = [];
                byPartition[msg.Partition] = list;
            }

            list.Add(msg);
            totalConsumed++;
            if (totalConsumed >= totalExpected)
            {
                break;
            }
        }

        await Assert.That(totalConsumed).IsEqualTo(totalExpected);

        // Verify per-partition ordering (filter out warmup messages)
        for (int p = 0; p < PartitionCount; p++)
        {
            var partitionMessages = byPartition[p]
                .Where(m => m.Value != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(MessagesPerPartition);

            for (int i = 0; i < MessagesPerPartition; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-msg-{i:D4}");
            }
        }
    }

    [Test]
    public async Task MultiInflight_ConcurrentProduction_AllMessagesDelivered()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int ThreadCount = 5;
        const int MessagesPerThread = 200;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-inflight-concurrent")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Multiple threads producing concurrently to the same partition
        Task[] tasks = Enumerable.Range(0, ThreadCount).Select(async threadId =>
        {
            for (int i = 0; i < MessagesPerThread; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = "same-key",
                    Value = $"t{threadId}-msg-{i:D3}"
                }, CancellationToken.None);
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        // Consume and verify all messages delivered
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        int totalExpected = ThreadCount * MessagesPerThread;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= totalExpected)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(totalExpected);

        // Verify monotonically increasing offsets (per-partition ordering)
        for (int i = 1; i < messages.Count; i++)
        {
            await Assert.That(messages[i].Offset).IsGreaterThan(messages[i - 1].Offset);
        }
    }

    [Test]
    public async Task MultiInflight_HighVolume_SmallBatches_NoDataLoss()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 2000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-inflight-high-volume")
            .WithAcks(Acks.All)
            .WithBatchSize(256) // Very small to force many batch rotations
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "volume-key",
                Value = $"vol-{i:D4}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(MessageCount);

        // Verify no data loss — all expected values are present
        var receivedValues = messages.Select(m => m.Value).ToHashSet();
        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(receivedValues.Contains($"vol-{i:D4}")).IsTrue();
        }
    }

    [Test]
    public async Task MultiInflight_FireAndForget_OrderingPreserved()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 1000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-inflight-fire-and-forget")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "faf-key",
                Value = $"faf-{i:D4}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(MessageCount);

        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"faf-{i:D4}");
        }
    }

    [Test]
    public async Task SingleInflight_DefaultConfig_DeliversAllMessages()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 100;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-non-idempotent-single-inflight")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "non-idemp-key",
                Value = $"ni-{i:D3}"
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(MessageCount);

        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"ni-{i:D3}");
        }
    }

    // This validates cross-partition coalescing, not shared-broker saturation.
    // Run alone so the test's 30-second broker retention does not trim early partitions.
    [Test, NotInParallel]
    public async Task MultiInflight_WithCoalescing_OrderingPreserved()
    {
        const int PartitionCount = 8;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        const int MessagesPerPartition = 500;

        await using IKafkaProducer<int, string> producer = await Kafka.CreateProducer<int, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-inflight-coalescing")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(5)) // Higher linger to trigger coalescing
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warm up all partitions so this test covers coalescing rather than initial
        // partition metadata recovery.
        for (int p = 0; p < PartitionCount; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<int, string>
            {
                Topic = topic,
                Key = -1,
                Value = "warmup",
                Partition = p
            }, CancellationToken.None);
        }

        // Produce to all partitions to trigger coalescing
        for (int i = 0; i < MessagesPerPartition; i++)
        {
            for (int p = 0; p < PartitionCount; p++)
            {
                await producer.FireAsync(new ProducerMessage<int, string>
                {
                    Topic = topic,
                    Partition = p,
                    Key = p,
                    Value = $"coal-p{p}-{i:D4}"
                });
            }
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<int, string> consumer = await Kafka.CreateConsumer<int, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var partitions = Enumerable.Range(0, PartitionCount)
            .Select(p => new TopicPartition(topic, p))
            .ToList();
        consumer.Assign(partitions.ToArray());

        int totalExpected = PartitionCount * MessagesPerPartition + PartitionCount; // +warmup
        var byPartition = new Dictionary<int, List<ConsumeResult<int, string>>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        int totalConsumed = 0;

        await foreach (ConsumeResult<int, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            if (!byPartition.TryGetValue(msg.Partition, out List<ConsumeResult<int, string>>? list))
            {
                list = [];
                byPartition[msg.Partition] = list;
            }

            list.Add(msg);
            totalConsumed++;
            if (totalConsumed >= totalExpected)
            {
                break;
            }
        }

        await Assert.That(totalConsumed).IsEqualTo(totalExpected);

        // Verify per-partition ordering (filter out warmup messages)
        for (int p = 0; p < PartitionCount; p++)
        {
            var partitionMessages = byPartition[p]
                .Where(m => m.Value != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(MessagesPerPartition);

            for (int i = 0; i < MessagesPerPartition; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"coal-p{p}-{i:D4}");
            }
        }
    }
}
