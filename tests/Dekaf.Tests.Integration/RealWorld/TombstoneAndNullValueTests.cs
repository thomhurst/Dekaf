using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Tests for tombstone (null value) handling and null key/value combinations.
/// Tombstones are critical for log compaction and delete semantics in Kafka.
/// </summary>
[Category("MessagingPatterns")]
public sealed class TombstoneAndNullValueTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task NullValue_ProduceAndConsume_RoundTrips()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string?> producer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "tombstone-key",
            Value = null
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string?> consumer = await Kafka.CreateConsumer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string?>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("tombstone-key");
        await Assert.That(result.Value.Value).IsNull();
    }

    [Test]
    public async Task NullKey_ProduceAndConsume_RoundTrips()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string?, string> producer = await Kafka.CreateProducer<string?, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithKeySerializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string?, string>
        {
            Topic = topic,
            Key = null,
            Value = "value-with-null-key"
        }, CancellationToken.None);

        await using IKafkaConsumer<string?, string> consumer = await Kafka.CreateConsumer<string?, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string?, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsNull();
        await Assert.That(result.Value.Value).IsEqualTo("value-with-null-key");
    }

    [Test]
    public async Task MixedNullAndNonNull_AllDeliveredCorrectly()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string?> producer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce a mix of normal values and tombstones
        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "key-1",
            Value = "normal-value"
        }, CancellationToken.None);
        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "key-2",
            Value = null // tombstone
        }, CancellationToken.None);
        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "key-3",
            Value = "another-value"
        }, CancellationToken.None);
        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "key-4",
            Value = null // tombstone
        }, CancellationToken.None);
        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "key-5",
            Value = ""  // empty string (NOT a tombstone)
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string?> consumer = await Kafka.CreateConsumer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string?>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string?> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 5)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(5);

        // Verify each message
        await Assert.That(messages[0].Value).IsEqualTo("normal-value");
        await Assert.That(messages[1].Value).IsNull();           // tombstone
        await Assert.That(messages[2].Value).IsEqualTo("another-value");
        await Assert.That(messages[3].Value).IsNull();           // tombstone
        await Assert.That(messages[4].Value).IsEqualTo("");      // empty string
    }

    [Test]
    public async Task Tombstone_WithHeaders_HeadersPreserved()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string?> producer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var headers = new Headers
        {
            { "reason", "deleted"u8.ToArray() },
            { "deleted-by", "admin"u8.ToArray() }
        };

        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "deleted-record",
            Value = null,
            Headers = headers
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string?> consumer = await Kafka.CreateConsumer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string?>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsNull();
        // >= 2 because TUnit's ActivityListener may inject a traceparent header
        await Assert.That(result.Value.Headers.Count).IsGreaterThanOrEqualTo(2);

        Header reason = result.Value.Headers.First(h => h.Key == "reason");
        await Assert.That(reason.GetValueAsString()).IsEqualTo("deleted");
    }

    [Test]
    public async Task TombstoneSequence_SetThenDelete_BothVisible()
    {
        // Simulates a key being set and then deleted
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string?> producer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Set the value
        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "user-123",
            Value = "{\"name\":\"Alice\",\"email\":\"alice@example.com\"}"
        }, CancellationToken.None);

        // Delete the value (tombstone)
        await producer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "user-123",
            Value = null
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string?> consumer = await Kafka.CreateConsumer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string?>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string?> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 2)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(2);
        await Assert.That(messages[0].Key).IsEqualTo("user-123");
        await Assert.That(messages[0].Value).IsNotNull();
        await Assert.That(messages[1].Key).IsEqualTo("user-123");
        await Assert.That(messages[1].Value).IsNull();
    }

    [Test]
    public async Task ByteArray_NullValue_ProduceAndConsume()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Produce a normal byte[] message
        await using IKafkaProducer<string, byte[]> producer = await Kafka.CreateProducer<string, byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, byte[]>
        {
            Topic = topic,
            Key = "bytes-key",
            Value = [1, 2, 3, 4, 5]
        }, CancellationToken.None);

        // Produce a null value (tombstone) using nullable string producer
        await using IKafkaProducer<string, string?> nullProducer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(Serializers.NullableString)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await nullProducer.ProduceAsync(new ProducerMessage<string, string?>
        {
            Topic = topic,
            Key = "bytes-key",
            Value = null
        }, CancellationToken.None);

        await using IKafkaConsumer<string, byte[]> consumer = await Kafka.CreateConsumer<string, byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, byte[]>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, byte[]> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 2)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(2);
        await Assert.That(messages[0].Value).IsNotNull();
        await Assert.That(messages[0].Value.Length).IsEqualTo(5);
    }
}
