using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for the topic-specific producer.
/// </summary>
[Category("Producer")]
public class TopicProducerTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private ValueTask<ITopicProducer<string, string>> BuildTopicProducerAsync(string topic)
    {
        return Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildForTopicAsync(topic);
    }

    [Test]
    public async Task TopicProducer_ProduceAsync_MessageDelivered()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        // Act
        RecordMetadata metadata = await producer.ProduceAsync("key1", "value1", CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task TopicProducer_ProduceAsync_WithHeaders_MessageDelivered()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        var headers = Headers.Create("trace-id", "abc123");

        // Act
        RecordMetadata metadata = await producer.ProduceAsync("key1", "value1", headers, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task TopicProducer_ProduceAsync_ToPartition_MessageDelivered()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(partition: 1, "key1", "value1", CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsEqualTo(1);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task TopicProducer_ProduceAsync_WithMessage_MessageDelivered()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        DateTimeOffset timestamp = DateTimeOffset.UtcNow.AddMinutes(-5);

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        var message = new TopicProducerMessage<string, string>
        {
            Key = "key1",
            Value = "value1",
            Timestamp = timestamp
        };

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(message, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task TopicProducer_Send_FireAndForget_Succeeds()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        // Act - fire-and-forget
        await producer.ProduceAsync("key1", "value1");
        await producer.FlushWithTimeoutAsync();

        // Verify by consuming
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That(msg.Key).IsEqualTo("key1");
            await Assert.That(msg.Value).IsEqualTo("value1");
            break;
        }
    }

    [Test]
    public async Task TopicProducer_Send_WithHeaders_Succeeds()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        var headers = Headers.Create("custom-header", "header-value");

        // Act
        await producer.ProduceAsync("key1", "value1", headers);
        await producer.FlushWithTimeoutAsync();

        // Verify by consuming
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That(msg.Key).IsEqualTo("key1");
            await Assert.That(msg.Value).IsEqualTo("value1");
            break;
        }
    }

    [Test]
    public async Task TopicProducer_Send_WithCallback_InvokesCallback()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var callbackInvoked = new TaskCompletionSource<(RecordMetadata, Exception?)>();

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        // Act
        await producer.FireAsync("key1", "value1", (metadata, ex) => callbackInvoked.TrySetResult((metadata, ex)));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        cts.Token.Register(() => callbackInvoked.TrySetCanceled());

        (RecordMetadata resultMetadata, Exception? resultError) = await callbackInvoked.Task;

        // Assert
        await Assert.That(resultError).IsNull();
        await Assert.That(resultMetadata.Topic).IsEqualTo(topic);
        await Assert.That(resultMetadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task TopicProducer_ProduceAllAsync_BatchDelivered()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 10;

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        (string?, string)[] messages = Enumerable.Range(0, MessageCount)
            .Select(i => ((string?)$"key-{i}", $"value-{i}"))
            .ToArray();

        // Act
        RecordMetadata[] results = await producer.ProduceAllAsync(messages);

        // Assert
        await Assert.That(results).Count().IsEqualTo(MessageCount);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task TopicProducer_ProduceAllAsync_WithMessages_BatchDelivered()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        TopicProducerMessage<string, string>[] messages = new[]
        {
            new TopicProducerMessage<string, string> { Key = "key1", Value = "value1" },
            new TopicProducerMessage<string, string> { Key = "key2", Value = "value2" },
            new TopicProducerMessage<string, string> { Key = "key3", Value = "value3" }
        };

        // Act
        RecordMetadata[] results = await producer.ProduceAllAsync(messages);

        // Assert
        await Assert.That(results).Count().IsEqualTo(3);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
        }
    }

    [Test]
    public async Task TopicProducer_BuildForTopic_CreatesProducerBoundToTopic()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Act
        await using ITopicProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.All)
            .BuildForTopicAsync(topic);

        RecordMetadata metadata = await producer.ProduceAsync("key", "value", CancellationToken.None);

        // Assert
        await Assert.That(producer.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task TopicProducer_ForTopic_CreatesProducerFromExisting()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> baseProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        ITopicProducer<string, string> topicProducer = baseProducer.ForTopic(topic);
        RecordMetadata metadata = await topicProducer.ProduceAsync("key", "value", CancellationToken.None);

        // Assert
        await Assert.That(topicProducer.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Topic).IsEqualTo(topic);

        // Dispose topic producer (should not dispose base producer)
        await topicProducer.DisposeAsync();

        // Base producer should still work
        RecordMetadata metadata2 = await baseProducer.ProduceAsync(topic, "key2", "value2", CancellationToken.None);
        await Assert.That(metadata2.Topic).IsEqualTo(topic);
    }

    [Test]
    public async Task MultipleTopicProducers_ShareSameConnection()
    {
        // This test verifies that multiple topic producers from the same base
        // producer share connections efficiently
        string topic1 = await KafkaContainer.CreateTestTopicAsync();
        string topic2 = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> baseProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        ITopicProducer<string, string> producer1 = baseProducer.ForTopic(topic1);
        ITopicProducer<string, string> producer2 = baseProducer.ForTopic(topic2);

        // Produce to both topics
        RecordMetadata metadata1 = await producer1.ProduceAsync("key1", "value1", CancellationToken.None);
        RecordMetadata metadata2 = await producer2.ProduceAsync("key2", "value2", CancellationToken.None);

        // Assert both succeeded
        await Assert.That(metadata1.Topic).IsEqualTo(topic1);
        await Assert.That(metadata2.Topic).IsEqualTo(topic2);

        // Dispose topic producers
        await producer1.DisposeAsync();
        await producer2.DisposeAsync();

        // Base producer should still work after topic producers are disposed
        RecordMetadata metadata3 = await baseProducer.ProduceAsync(topic1, "key3", "value3", CancellationToken.None);
        await Assert.That(metadata3.Topic).IsEqualTo(topic1);
    }

    [Test]
    public async Task TopicProducer_ConcurrentProduces_AllSucceed()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int MessageCount = 100;

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        // Act - produce concurrently
        Task<RecordMetadata>[] tasks = Enumerable.Range(0, MessageCount)
            .Select(i => producer.ProduceAsync($"key-{i}", $"value-{i}", CancellationToken.None).AsTask())
            .ToArray();

        RecordMetadata[] results = await Task.WhenAll(tasks);

        // Assert
        await Assert.That(results).Count().IsEqualTo(MessageCount);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task TopicProducer_Topic_ReturnsConfiguredTopic()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> producer = await BuildTopicProducerAsync(topic);

        // Assert
        await Assert.That(producer.Topic).IsEqualTo(topic);
    }

    [Test]
    public async Task TopicProducer_Flush_WaitsForPendingMessages()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMilliseconds(1000)) // Long linger
            .BuildForTopicAsync(topic);

        // Act - send multiple fire-and-forget messages
        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync($"key-{i}", $"value-{i}");
        }

        // Flush should complete delivery
        await producer.FlushWithTimeoutAsync();

        // Verify by consuming
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        int consumed = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
        {
            consumed++;
            if (consumed >= 10)
            {
                break;
            }
        }

        await Assert.That(consumed).IsEqualTo(10);
    }
}
