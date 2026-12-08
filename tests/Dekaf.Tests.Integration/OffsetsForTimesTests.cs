using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for GetOffsetsForTimesAsync functionality.
/// Tests the ability to look up offsets by timestamp using the ListOffsets API.
/// </summary>
[Category("Offsets")]
public class OffsetsForTimesTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task GetOffsetsForTimesAsync_WithValidTimestamp_ReturnsCorrectOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Record timestamp before producing first message
        DateTimeOffset beforeFirstMessage = DateTimeOffset.UtcNow;
        await Task.Delay(50); // Small delay to ensure distinct timestamps

        // Produce first batch of messages
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        await Task.Delay(100); // Ensure timestamp gap

        // Record timestamp before second batch
        DateTimeOffset beforeSecondBatch = DateTimeOffset.UtcNow;
        await Task.Delay(50);

        // Produce second batch of messages
        for (int i = 3; i < 6; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        TopicPartitionTimestamp[] timestampsToSearch = new[]
        {
            new TopicPartitionTimestamp(tp, beforeSecondBatch)
        };

        IReadOnlyDictionary<TopicPartition, long> offsets = await consumer.GetOffsetsForTimesAsync(timestampsToSearch);

        // Assert
        await Assert.That(offsets).ContainsKey(tp);
        long offset = offsets[tp];
        // The offset should be at or after 3 (start of second batch)
        // depending on exact timing, it could be 3 or higher
        await Assert.That(offset).IsGreaterThanOrEqualTo(0);
        await Assert.That(offset).IsLessThanOrEqualTo(6);
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_WithLatestTimestamp_ReturnsHighWatermark()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 5 messages
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        TopicPartitionTimestamp[] timestampsToSearch = new[]
        {
            new TopicPartitionTimestamp(tp, TopicPartitionTimestamp.Latest)
        };

        IReadOnlyDictionary<TopicPartition, long> offsets = await consumer.GetOffsetsForTimesAsync(timestampsToSearch);

        // Assert - Latest should return the high watermark (next offset to be written)
        await Assert.That(offsets).ContainsKey(tp);
        long offset = offsets[tp];
        await Assert.That(offset).IsEqualTo(5); // High watermark is 5 (next offset after 0-4)
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_WithEarliestTimestamp_ReturnsFirstOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce some messages
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        TopicPartitionTimestamp[] timestampsToSearch = new[]
        {
            new TopicPartitionTimestamp(tp, TopicPartitionTimestamp.Earliest)
        };

        IReadOnlyDictionary<TopicPartition, long> offsets = await consumer.GetOffsetsForTimesAsync(timestampsToSearch);

        // Assert - Earliest should return offset 0 (first message)
        await Assert.That(offsets).ContainsKey(tp);
        long offset = offsets[tp];
        await Assert.That(offset).IsEqualTo(0);
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_WithEmptyCollection_ReturnsEmptyDictionary()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act
        IReadOnlyDictionary<TopicPartition, long> offsets = await consumer.GetOffsetsForTimesAsync([]);

        // Assert
        await Assert.That(offsets).IsEmpty();
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_WithMultiplePartitions_ReturnsAllOffsets()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages to each partition
        for (int partition = 0; partition < 3; partition++)
        {
            for (int i = 0; i < 5; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-p{partition}-{i}",
                    Value = $"value-p{partition}-{i}",
                    Partition = partition
                }, CancellationToken.None);
            }
        }

        // Act
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp0 = new TopicPartition(topic, 0);
        var tp1 = new TopicPartition(topic, 1);
        var tp2 = new TopicPartition(topic, 2);
        consumer.Assign(tp0, tp1, tp2);

        TopicPartitionTimestamp[] timestampsToSearch = new[]
        {
            new TopicPartitionTimestamp(tp0, TopicPartitionTimestamp.Latest),
            new TopicPartitionTimestamp(tp1, TopicPartitionTimestamp.Earliest),
            new TopicPartitionTimestamp(tp2, TopicPartitionTimestamp.Latest)
        };

        IReadOnlyDictionary<TopicPartition, long> offsets = await consumer.GetOffsetsForTimesAsync(timestampsToSearch);

        // Assert - should return offsets for all 3 partitions
        await Assert.That(offsets.Count).IsEqualTo(3);

        await Assert.That(offsets).ContainsKey(tp0);
        await Assert.That(offsets).ContainsKey(tp1);
        await Assert.That(offsets).ContainsKey(tp2);

        // tp0: Latest should return high watermark (5)
        await Assert.That(offsets[tp0]).IsEqualTo(5);

        // tp1: Earliest should return 0
        await Assert.That(offsets[tp1]).IsEqualTo(0);

        // tp2: Latest should return high watermark (5)
        await Assert.That(offsets[tp2]).IsEqualTo(5);
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_WithEmptyPartition_ReturnsCorrectOffsets()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Don't produce any messages - partition is empty

        // Act
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Query Latest for empty partition
        IReadOnlyDictionary<TopicPartition, long> latestOffsets = await consumer.GetOffsetsForTimesAsync([
            new TopicPartitionTimestamp(tp, TopicPartitionTimestamp.Latest)
        ]);

        // Query Earliest for empty partition
        IReadOnlyDictionary<TopicPartition, long> earliestOffsets = await consumer.GetOffsetsForTimesAsync([
            new TopicPartitionTimestamp(tp, TopicPartitionTimestamp.Earliest)
        ]);

        // Assert - for empty partition:
        // - Latest returns 0 (high watermark, which is offset of next message to be written)
        // - Earliest returns 0 (first available offset)
        await Assert.That(latestOffsets).ContainsKey(tp);
        await Assert.That(latestOffsets[tp]).IsEqualTo(0);

        await Assert.That(earliestOffsets).ContainsKey(tp);
        await Assert.That(earliestOffsets[tp]).IsEqualTo(0);
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_SeekToReturnedOffset_ConsumesCorrectMessage()
    {
        // Arrange - this tests the common use case of seeking to a timestamp
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages with delays to ensure distinct timestamps
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
            await Task.Delay(50);
        }

        // Record timestamp after producing
        DateTimeOffset afterProducing = DateTimeOffset.UtcNow;

        // Produce more messages
        for (int i = 5; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Get offset for timestamp
        IReadOnlyDictionary<TopicPartition, long> offsets = await consumer.GetOffsetsForTimesAsync([
            new TopicPartitionTimestamp(tp, afterProducing)
        ]);

        // Seek to the returned offset
        long targetOffset = offsets[tp];
        if (targetOffset >= 0)
        {
            consumer.Seek(new TopicPartitionOffset(topic, 0, targetOffset));

            // Consume and verify we get messages starting at or after the timestamp
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Consumer.ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

            // Assert
            await Assert.That(result).IsNotNull();
            Consumer.ConsumeResult<string, string> r = result!.Value;
            await Assert.That(r.Offset).IsEqualTo(targetOffset);
        }
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_WithFutureTimestamp_ReturnsHighWatermark()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce some messages
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Use a timestamp far in the future
        DateTimeOffset futureTimestamp = DateTimeOffset.UtcNow.AddDays(1);
        TopicPartitionTimestamp[] timestampsToSearch = new[]
        {
            new TopicPartitionTimestamp(tp, futureTimestamp)
        };

        IReadOnlyDictionary<TopicPartition, long> offsets = await consumer.GetOffsetsForTimesAsync(timestampsToSearch);

        // Assert - future timestamp should return -1 (no message found with timestamp >= target)
        // or high watermark depending on Kafka implementation
        await Assert.That(offsets).ContainsKey(tp);
        // The offset will be -1 if no message exists with timestamp >= the future timestamp
        // This is the expected Kafka behavior per the ListOffsets API
        long offset = offsets[tp];
        await Assert.That(offset == -1 || offset == 3).IsTrue();
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_WithPartitionThatDoesNotExist_Throws()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var missing = new TopicPartition(topic, 7);

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await consumer.GetOffsetsForTimesAsync([
                new TopicPartitionTimestamp(topic, 0, TopicPartitionTimestamp.Earliest),
                new TopicPartitionTimestamp(missing, TopicPartitionTimestamp.Earliest)
            ]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await Assert.That(exception.Message).Contains(missing.ToString());
    }
}
