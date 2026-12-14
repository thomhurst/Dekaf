using System.Buffers;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for custom serializer/deserializer error handling.
/// Verifies that exceptions from user-provided serializers/deserializers are
/// properly propagated and do not corrupt internal producer/consumer state.
/// Closes #210
/// </summary>
[Category("Serialization")]
public class CustomSerializerErrorTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    /// <summary>
    /// A value serializer that throws on a specific trigger value.
    /// For all other values, delegates to the built-in string serializer.
    /// </summary>
    private sealed class ThrowingValueSerializer : ISerializer<string>
    {
        public const string TriggerValue = "__THROW__";

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            if (value == TriggerValue)
            {
                throw new InvalidOperationException("Serializer intentionally threw for test");
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    /// <summary>
    /// A value deserializer that throws on a specific trigger value.
    /// For all other values, delegates to the built-in string deserializer.
    /// </summary>
    private sealed class ThrowingValueDeserializer : IDeserializer<string>
    {
        public const string TriggerValue = "__THROW__";

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            // Peek at the value first using the built-in deserializer
            string result = Serializers.String.Deserialize(data, context);

            if (result == TriggerValue)
            {
                throw new InvalidOperationException("Deserializer intentionally threw for test");
            }

            return result;
        }
    }

    [Test]
    public async Task Producer_WithThrowingSerializer_ProduceAsyncPropagatesException()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-throwing-serializer")
            .WithValueSerializer(new ThrowingValueSerializer())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act & Assert - ProduceAsync should propagate the serializer exception
        await Assert.That(async () =>
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = ThrowingValueSerializer.TriggerValue
            }, CancellationToken.None);
        }).Throws<InvalidOperationException>()
          .WithMessage("Serializer intentionally threw for test");
    }

    [Test]
    public async Task Producer_AfterSerializerThrows_SubsequentMessageSucceeds()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-serializer-recovery")
            .WithValueSerializer(new ThrowingValueSerializer())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - first message triggers serializer exception
        try
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key-bad",
                Value = ThrowingValueSerializer.TriggerValue
            }, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // Expected - serializer threw
        }

        // Act - second message with a normal value should succeed
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-good",
            Value = "normal-value"
        }, CancellationToken.None);

        // Assert - producer internal state was not corrupted
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);

        // Verify by consuming the successfully produced message
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-serializer-recovery")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Key).IsEqualTo("key-good");
        await Assert.That(consumed.Value.Value).IsEqualTo("normal-value");
    }

    [Test]
    public async Task Consumer_WithThrowingDeserializer_ConsumeLoopReceivesError()
    {
        // Arrange - produce a message with the trigger value using default serializers
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-for-deser-error")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = ThrowingValueDeserializer.TriggerValue
        }, CancellationToken.None);

        // Act - consume with a throwing deserializer
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-throwing-deser")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(new ThrowingValueDeserializer())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Assert - the consume loop should surface the deserializer exception
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
            {
                // Should not reach here - exception expected before yield
            }
        }).Throws<RecordDeserializationException>();
    }

    [Test]
    public async Task Consumer_AfterDeserializerThrows_SubsequentMessagesCanBeConsumed()
    {
        // Arrange - produce two messages: one that triggers the error and one normal
        string topic = await KafkaContainer.CreateTestTopicAsync(keepOldRecords: true);
        string deadLetterTopic = await KafkaContainer.CreateTestTopicAsync();
        var failedTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_123L);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-for-deser-recovery")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Message 1: will trigger deserializer error
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-bad",
            Value = ThrowingValueDeserializer.TriggerValue,
            Timestamp = failedTimestamp,
            Headers = new Headers()
                .Add("trace-id", "abc123")
                .Add("nullable", (byte[]?)null)
        }, CancellationToken.None);

        // Message 2: normal message
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-good",
            Value = "normal-value"
        }, CancellationToken.None);

        // Act - consume with a throwing deserializer, first attempt will fail
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-deser-recovery")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(new ThrowingValueDeserializer())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // First consume attempt - should throw on the bad message
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        RecordDeserializationException? caughtException = null;

        try
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts1.Token))
            {
                // Should throw before yielding
            }
        }
        catch (RecordDeserializationException exception)
        {
            caughtException = exception;
        }

        await Assert.That(caughtException).IsNotNull();
        RecordDeserializationException failedRecord = caughtException!;
        // Stop background prefetch from repeatedly refilling the failed offset while the
        // dead-letter write completes. Seek drains any in-flight fetch before Resume.
        consumer.Pause(tp);
        await Assert.That(failedRecord.Origin).IsEqualTo(DeserializationExceptionOrigin.Value);
        await Assert.That(failedRecord.TopicPartition).IsEqualTo(tp);
        await Assert.That(failedRecord.Offset).IsEqualTo(0L);
        await Assert.That(failedRecord.Timestamp).IsEqualTo(failedTimestamp);
        await Assert.That(failedRecord.KeyData).IsEquivalentTo("key-bad"u8.ToArray(), EqualityComparer<byte>.Default);
        await Assert.That(failedRecord.ValueData)
            .IsEquivalentTo(Encoding.UTF8.GetBytes(ThrowingValueDeserializer.TriggerValue), EqualityComparer<byte>.Default);
        await Assert.That(failedRecord.Headers[0].Key).IsEqualTo("trace-id");
        await Assert.That(failedRecord.Headers[1].IsValueNull).IsTrue();
        await Assert.That(failedRecord.InnerException).IsTypeOf<InvalidOperationException>();

        await using (IKafkaProducer<byte[]?, byte[]?> deadLetterProducer = await Kafka.CreateProducer<byte[]?, byte[]?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-deser-dlq")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            RecordMetadata deadLetterMetadata = await deadLetterProducer.ProduceAsync(
                new ProducerMessage<byte[]?, byte[]?>
                {
                    Topic = deadLetterTopic,
                    Key = failedRecord.KeyData,
                    Value = failedRecord.ValueData,
                    Timestamp = failedRecord.Timestamp,
                    Headers = DeadLetterHeaders.Build(failedRecord, 1, includeException: true)
                },
                CancellationToken.None);

            await Assert.That(deadLetterMetadata.Offset).IsEqualTo(0L);
        }

        // Seek past the bad message to offset 1 (the normal message)
        consumer.Seek(new TopicPartitionOffset(topic, 0, 1));
        consumer.Resume(tp);

        // Second consume attempt - should succeed for the normal message
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token);

        // Assert - the consumer recovered and consumed the next message
        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Key).IsEqualTo("key-good");
        await Assert.That(consumed.Value.Value).IsEqualTo("normal-value");
    }
}
