using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Integration tests for backpressure and flow control behavior.
/// Verifies buffer memory limits, MaxBlock timeouts, and consumer pause/resume functionality.
/// </summary>
[Category("Backpressure")]
public sealed class BackpressureTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test, NotInParallel]
    public async Task Producer_SmallBufferMemory_AllMessagesDelivered()
    {
        // Arrange - use small buffer memory (1MB) to force backpressure
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3).ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-small-buffer")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithBufferMemory(1_048_576) // 1MB buffer
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - send more than 1MB of data (2MB+)
        string messageValue = new string('x', 1000); // 1KB per message
        const int MessageCount = 2500; // ~2.5MB total

        var produceTasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            produceTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = messageValue
            }, CancellationToken.None));
        }

        var results = new List<RecordMetadata>();
        foreach (ValueTask<RecordMetadata> task in produceTasks)
        {
            results.Add(await task.ConfigureAwait(false));
        }

        // Assert - all messages should eventually be delivered
        await Assert.That(results).Count().IsEqualTo(MessageCount);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task Consumer_PausePartition_TracksStateCorrectly()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-pause")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act & Assert - verify pause state tracking
        await Assert.That(consumer.Paused.Contains(tp)).IsFalse();

        consumer.Pause(tp);
        await Assert.That(consumer.Paused.Contains(tp)).IsTrue();
        await Assert.That(consumer.Paused.Count).IsEqualTo(1);

        // Pausing again is idempotent
        consumer.Pause(tp);
        await Assert.That(consumer.Paused.Count).IsEqualTo(1);

        consumer.Resume(tp);
        await Assert.That(consumer.Paused.Contains(tp)).IsFalse();
        await Assert.That(consumer.Paused.Count).IsEqualTo(0);

        // Resuming when not paused is safe
        consumer.Resume(tp);
        await Assert.That(consumer.Paused.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Consumer_PauseAndResume_ResumesFromCorrectOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-pause-resume")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 10 messages
        for (int i = 0; i < 10; i++)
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
            .WithClientId("test-consumer-pause-resume")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Consume first 3 messages
        var consumed = new List<ConsumeResult<string, string>>();
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts1.Token).ConfigureAwait(false))
        {
            consumed.Add(msg);
            if (consumed.Count >= 3)
            {
                break;
            }
        }

        await Assert.That(consumed).Count().IsEqualTo(3);

        // Pause
        consumer.Pause(tp);
        await Assert.That(consumer.Paused.Contains(tp)).IsTrue();

        // Resume
        consumer.Resume(tp);
        await Assert.That(consumer.Paused.Contains(tp)).IsFalse();

        // Should continue from offset 3
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? afterResume = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token).ConfigureAwait(false);

        await Assert.That(afterResume).IsNotNull();
        await Assert.That(afterResume!.Value.Offset).IsEqualTo(3);
        await Assert.That(afterResume.Value.Value).IsEqualTo("value-3");
    }

    [Test]
    public async Task Consumer_HighThroughputPreset_ConsumesLargerBatches()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3).ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-high-throughput")
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages
        const int MessageCount = 500;
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.FireAsync(topic, $"key-{i}", $"value-{i}");
        }

        await producer.FlushWithTimeoutAsync();

        // Act - consume with high throughput preset
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-high-throughput")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .ForHighThroughput()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        int consumedCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token).ConfigureAwait(false))
        {
            consumedCount++;
            if (consumedCount >= MessageCount)
            {
                break;
            }
        }

        // Assert - should consume all messages
        await Assert.That(consumedCount).IsEqualTo(MessageCount);
    }
}
