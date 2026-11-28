using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Integration tests for producer error handling and edge cases.
/// Verifies behavior with null values (tombstones), empty strings, large messages,
/// use-after-dispose, and fire-and-forget callbacks.
/// </summary>
[Category("Producer")]
public sealed class ProducerErrorHandlingTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Producer_NullValue_ProducesSuccessfully()
    {
        // Null values represent tombstones in Kafka (used for log compaction deletion)
        // The producer skips serialization for null values, producing a proper null record
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);

        await using IKafkaProducer<string, string?> producer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-null-value")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "tombstone-key",
            Value = null!
        }, CancellationToken.None).ConfigureAwait(false);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);

        // Verify by consuming - use Serializers.Null for deserialization since the value is null
        ISerde<string?> nullSerde = Serializers.Null<string>();
        await using IKafkaConsumer<string, string?> consumer = await Kafka.CreateConsumer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-null-value")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(nullSerde)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string?>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("tombstone-key");
        await Assert.That(result.Value.Value).IsNull();
    }

    [Test]
    public async Task Producer_EmptyStringKeyAndValue_ProducesSuccessfully()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-empty")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = string.Empty,
            Value = string.Empty
        }, CancellationToken.None).ConfigureAwait(false);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);

        // Verify round-trip
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-empty")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo(string.Empty);
        await Assert.That(result.Value.Value).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task Producer_VeryLargeMessage_1MB_ProducesSuccessfully()
    {
        // Arrange - 1MB message body (default max.request.size is 1MB)
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string largeValue = new string('x', 900_000); // ~900KB to stay under 1MB with overhead

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-large-1mb")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "large-key",
            Value = largeValue
        }, CancellationToken.None).ConfigureAwait(false);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);

        // Verify by consuming
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-large-1mb")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo(largeValue);
    }

    [Test]
    public async Task Producer_ProduceAfterDispose_ThrowsObjectDisposedException()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);

        IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-disposed")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.DisposeAsync().ConfigureAwait(false);

        // Act & Assert
        await Assert.That(async () =>
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = "value"
            }, CancellationToken.None).ConfigureAwait(false);
        }).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task Producer_SendWithCallback_ReceivesMetadata()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        var callbackInvoked = new TaskCompletionSource<(RecordMetadata Metadata, Exception? Error)>();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-callback")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - send with delivery callback
        await producer.FireAsync(
            new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "callback-key",
                Value = "callback-value"
            },
            (metadata, error) => callbackInvoked.TrySetResult((metadata, error)));

        // Wait for callback with timeout
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        cts.Token.Register(() => callbackInvoked.TrySetCanceled());

        (RecordMetadata resultMetadata, Exception? resultError) = await callbackInvoked.Task.ConfigureAwait(false);

        // Assert
        await Assert.That(resultError).IsNull();
        await Assert.That(resultMetadata.Topic).IsEqualTo(topic);
        await Assert.That(resultMetadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(resultMetadata.Offset).IsGreaterThanOrEqualTo(0);
    }
}
