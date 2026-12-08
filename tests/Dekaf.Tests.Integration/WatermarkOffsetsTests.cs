using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for watermark offsets functionality.
/// </summary>
[Category("Offsets")]
public class WatermarkOffsetsTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task GetWatermarkOffsets_ReturnsNull_WhenNoDataCached()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act - check watermarks before any consuming
        WatermarkOffsets? watermarks = consumer.GetWatermarkOffsets(tp);

        // Assert - should return null since no fetch has occurred
        await Assert.That(watermarks).IsNull();
    }

    [Test]
    public async Task GetWatermarkOffsets_ReturnsCachedValues_AfterConsuming()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Produce some messages first
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - consume messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Consume one message to trigger a fetch
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(result).IsNotNull();

        // Now check cached watermarks
        WatermarkOffsets? watermarks = consumer.GetWatermarkOffsets(tp);

        // Assert - watermarks should now be cached
        await Assert.That(watermarks).IsNotNull();
        await Assert.That(watermarks!.Value.Low).IsEqualTo(0);
        await Assert.That(watermarks!.Value.High).IsEqualTo(5);
    }

    [Test]
    public async Task QueryWatermarkOffsetsAsync_ReturnsCorrectOffsets()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Produce some messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - query watermarks directly from cluster
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        WatermarkOffsets watermarks = await consumer.QueryWatermarkOffsetsAsync(tp);

        // Assert
        await Assert.That(watermarks.Low).IsEqualTo(0);
        await Assert.That(watermarks.High).IsEqualTo(10);
    }

    [Test]
    public async Task QueryWatermarkOffsetsAsync_EmptyTopic_ReturnsZeroOffsets()
    {
        // Arrange - create topic but don't produce any messages
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);

        // Act
        WatermarkOffsets watermarks = await consumer.QueryWatermarkOffsetsAsync(tp);

        // Assert - empty topic should have (0, 0)
        await Assert.That(watermarks.Low).IsEqualTo(0);
        await Assert.That(watermarks.High).IsEqualTo(0);
    }

    [Test]
    public async Task QueryWatermarkOffsetsAsync_TopicWithMessages_ReturnsCorrectRange()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 3 messages
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);

        // Act - query initial watermarks
        WatermarkOffsets initialWatermarks = await consumer.QueryWatermarkOffsetsAsync(tp);

        // Assert initial state
        await Assert.That(initialWatermarks.Low).IsEqualTo(0);
        await Assert.That(initialWatermarks.High).IsEqualTo(3);

        // Produce more messages
        for (int i = 3; i < 7; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - query updated watermarks
        WatermarkOffsets updatedWatermarks = await consumer.QueryWatermarkOffsetsAsync(tp);

        // Assert updated state
        await Assert.That(updatedWatermarks.Low).IsEqualTo(0);
        await Assert.That(updatedWatermarks.High).IsEqualTo(7);
    }

    [Test]
    public async Task QueryWatermarkOffsetsAsync_AlsoCachesResult()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);

        // Verify no cached watermarks initially
        WatermarkOffsets? cachedBefore = consumer.GetWatermarkOffsets(tp);
        await Assert.That(cachedBefore).IsNull();

        // Act - query watermarks
        WatermarkOffsets queried = await consumer.QueryWatermarkOffsetsAsync(tp);

        // Assert - result should now be cached
        WatermarkOffsets? cachedAfter = consumer.GetWatermarkOffsets(tp);
        await Assert.That(cachedAfter).IsNotNull();
        await Assert.That(cachedAfter!.Value.Low).IsEqualTo(queried.Low);
        await Assert.That(cachedAfter!.Value.High).IsEqualTo(queried.High);
    }

    [Test]
    [Timeout(60_000)]
    public async Task AssignedQuery_RetainsWatermarksAfterUnassignAndInvalidatesOnReassign(
        CancellationToken testTimeout)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var partition = new TopicPartition(topic, 0);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("retained-watermark-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(testTimeout);
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, testTimeout);
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("retained-watermark-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(testTimeout);
        consumer.Assign(partition);

        WatermarkOffsets queried = await consumer.QueryWatermarkOffsetsAsync(partition, testTimeout);
        consumer.Unassign();

        await Assert.That(consumer.GetWatermarkOffsets(partition)).IsEqualTo(queried);

        consumer.Assign(partition);

        await Assert.That(consumer.GetWatermarkOffsets(partition)).IsNull();
    }

    [Test]
    public async Task GetWatermarkOffsets_MultiplePartitions_ReturnsSeparateValues()
    {
        // Arrange - create topic with multiple partitions
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce different amounts to different partitions
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-p0",
            Value = "value-p0",
            Partition = 0
        }, CancellationToken.None);

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-p1-{i}",
                Value = $"value-p1-{i}",
                Partition = 1
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp0 = new TopicPartition(topic, 0);
        var tp1 = new TopicPartition(topic, 1);
        var tp2 = new TopicPartition(topic, 2);

        // Act - query watermarks for each partition
        WatermarkOffsets watermarks0 = await consumer.QueryWatermarkOffsetsAsync(tp0);
        WatermarkOffsets watermarks1 = await consumer.QueryWatermarkOffsetsAsync(tp1);
        WatermarkOffsets watermarks2 = await consumer.QueryWatermarkOffsetsAsync(tp2);

        // Assert - each partition has its own watermarks
        await Assert.That(watermarks0.Low).IsEqualTo(0);
        await Assert.That(watermarks0.High).IsEqualTo(1); // 1 message

        await Assert.That(watermarks1.Low).IsEqualTo(0);
        await Assert.That(watermarks1.High).IsEqualTo(3); // 3 messages

        await Assert.That(watermarks2.Low).IsEqualTo(0);
        await Assert.That(watermarks2.High).IsEqualTo(0); // no messages
    }

    [Test]
    [Timeout(60_000)]
    public async Task CurrentLag_ReportsBehindCaughtUpAndExplicitRefresh(CancellationToken testTimeout)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var partition = new TopicPartition(topic, 0);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("lag-test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(testTimeout);

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, testTimeout);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("lag-test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(testTimeout);
        consumer.IncrementalAssign([new TopicPartitionOffset(topic, 0, 0)]);

        await Assert.That(await consumer.QueryCurrentLagAsync(partition, testTimeout)).IsEqualTo(5);

        for (int i = 0; i < 5; i++)
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), testTimeout);
            await Assert.That(result).IsNotNull();
        }

        await Assert.That(consumer.GetCurrentLag(partition)).IsEqualTo(0);

        for (int i = 5; i < 7; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, testTimeout);
        }

        long? cachedLag = consumer.GetCurrentLag(partition);
        await Assert.That(cachedLag is >= 0 and <= 2).IsTrue();
        await Assert.That(await consumer.QueryCurrentLagAsync(partition, testTimeout)).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(120_000)]
    public async Task OffsetQueries_MissingPartition_ThrowLeaderNotAvailable(
        bool topicExists,
        CancellationToken testTimeout)
    {
        // InMemoryMissingPartitionOffsetTests pins the same results for the in-memory clients.
        string topic = topicExists
            ? await KafkaContainer.CreateTestTopicAsync()
            : $"missing-{Guid.NewGuid():N}";
        var missing = new TopicPartition(topic, topicExists ? 1 : 0);
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("missing-partition-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(testTimeout);
        consumer.Assign(missing);
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();

        KafkaException? queryError = await Assert.That(async () =>
            await consumer.QueryWatermarkOffsetsAsync(missing, testTimeout)).Throws<KafkaException>();
        KafkaException? seekError = await Assert.That(async () =>
            await consumer.SeekToTailAsync(missing, 1, testTimeout)).Throws<KafkaException>();

        await Assert.That(queryError!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await Assert.That(seekError!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        foreach (OffsetSpec spec in Enum.GetValues<OffsetSpec>())
        {
            KafkaException? listError = await Assert.That(async () =>
                await admin.ListOffsetsAsync(
                    [new TopicPartitionOffsetSpec { TopicPartition = missing, Spec = spec, Timestamp = 0 }],
                    cancellationToken: testTimeout)).Throws<KafkaException>();
            await Assert.That(listError!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        }
    }
}
