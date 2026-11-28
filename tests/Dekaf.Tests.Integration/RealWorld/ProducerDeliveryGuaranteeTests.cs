using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Tests for producer delivery guarantees across different acks levels,
/// flush semantics, and callback-based production patterns.
/// </summary>
[Category("Producer")]
public sealed class ProducerDeliveryGuaranteeTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task AcksAll_AllReplicasAcknowledge_MessageDurable()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "durable-key",
            Value = "durable-value"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);

        // Verify message is readable
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, metadata.Partition));

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("durable-value");
    }

    [Test]
    public async Task AcksNone_FireAndForget_MessageDelivered()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Acks.None is fire-and-forget: the broker sends no ack and the producer cannot
        // retry, so a message sent before the partition leader is fully ready is silently
        // lost — the root cause of this test's intermittent "message not delivered" flake.
        // Durably warm up the partition first (a separate Acks.All producer retries until
        // the leader accepts) so the fire-and-forget send below reliably lands.
        await using (IKafkaProducer<string, string> warmupProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            await warmupProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "warmup",
                Value = "warmup"
            }, CancellationToken.None);
        }

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.None)
            .WithIdempotence(false)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // AcksNone doesn't wait for broker confirmation
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "fast-key",
            Value = "fast-value"
        }, CancellationToken.None);

        await producer.FlushWithTimeoutAsync();

        // Message should still be there (single broker, no failure)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        // Skip the durable warmup message and assert the fire-and-forget message arrived.
        ConsumeResult<string, string>? result;
        do
        {
            result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        }
        while (result is not null && result.Value.Value == "warmup");

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("fast-value");
    }

    [Test]
    public async Task Flush_UnderLoad_AllMessagesDelivered()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMilliseconds(50)) // Aggregate messages
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        const int messageCount = 500;
        for (int i = 0; i < messageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Flush should wait for all in-flight messages
        await producer.FlushWithTimeoutAsync();

        // Verify all messages were delivered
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
            if (messages.Count >= messageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(messageCount);
    }

    [Test]
    public async Task SendWithCallback_AllCallbacksInvoked()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        const int messageCount = 20;
        var callbackResults = new ConcurrentBag<(RecordMetadata Metadata, Exception? Error)>();
        int callbackCount = 0;

        for (int i = 0; i < messageCount; i++)
        {
            await producer.FireAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, (metadata, error) =>
            {
                callbackResults.Add((metadata, error));
                Interlocked.Increment(ref callbackCount);
            });
        }

        await producer.FlushWithTimeoutAsync();

        // Wait a bit for callbacks to complete
        var timeout = TimeSpan.FromSeconds(10);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (callbackCount < messageCount && sw.Elapsed < timeout)
        {
            await Task.Delay(100);
        }

        await Assert.That(callbackResults.Count).IsEqualTo(messageCount);

        // All callbacks should have succeeded (no errors)
        foreach ((RecordMetadata metadata, Exception? error) in callbackResults)
        {
            await Assert.That(error).IsNull();
            await Assert.That(metadata.Topic).IsEqualTo(topic);
            await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task MultipleFlush_NoDoubleCounting()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Batch 1
        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"batch1-key-{i}",
                Value = $"batch1-value-{i}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Batch 2
        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"batch2-key-{i}",
                Value = $"batch2-value-{i}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Extra flush (should be no-op)
        await producer.FlushWithTimeoutAsync();

        // Should have exactly 20 messages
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
            if (messages.Count >= 20)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(20);
    }

    [Test]
    [Arguments(30_000)]
    [Arguments(0)]
    public async Task DisposeFlushesInFlight_NoMessageLoss(int closeTimeoutMs)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Use a producer that will be disposed with in-flight messages
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMinutes(1))
            .WithCloseTimeout(TimeSpan.FromMilliseconds(closeTimeoutMs))
            .BuildAsync())
        {
            for (int i = 0; i < 30; i++)
            {
                await producer.FireAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-{i}",
                    Value = $"value-{i}"
                });
            }
            // DisposeAsync should flush remaining messages
        }

        // Verify messages arrived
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
            if (messages.Count >= 30)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(30);
    }

    [Test]
    public async Task ProduceToMultipleTopics_AllTopicsGetMessages()
    {
        string topic1 = await KafkaContainer.CreateTestTopicAsync();
        string topic2 = await KafkaContainer.CreateTestTopicAsync();
        string topic3 = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce to all three topics
        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic1,
                Key = $"t1-key-{i}",
                Value = $"t1-value-{i}"
            }, CancellationToken.None);
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic2,
                Key = $"t2-key-{i}",
                Value = $"t2-value-{i}"
            }, CancellationToken.None);
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic3,
                Key = $"t3-key-{i}",
                Value = $"t3-value-{i}"
            }, CancellationToken.None);
        }

        // Verify each topic
        foreach ((string? topic, string? prefix) in new[] { (topic1, "t1"), (topic2, "t2"), (topic3, "t3") })
        {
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
                if (messages.Count >= 10)
                {
                    break;
                }
            }

            await Assert.That(messages).Count().IsEqualTo(10);
            await Assert.That(messages[0].Value).StartsWith($"{prefix}-value-");
        }
    }

    [Test]
    public async Task ProduceWithTimestamp_TimestampPreserved()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        DateTimeOffset timestamp = DateTimeOffset.UtcNow;

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "ts-key",
            Value = "ts-value",
            Timestamp = timestamp
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));

        await Assert.That(result).IsNotNull();
        // Kafka stores timestamps at millisecond precision
        long expectedMs = timestamp.ToUnixTimeMilliseconds();
        long actualMs = result!.Value.Timestamp.ToUnixTimeMilliseconds();
        await Assert.That(actualMs).IsEqualTo(expectedMs);
    }
}
