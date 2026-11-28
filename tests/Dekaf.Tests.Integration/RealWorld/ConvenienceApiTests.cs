using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Tests for convenience APIs and builder presets that simplify common usage patterns.
/// These verify that the "happy path" shorthand APIs work correctly for quick setups.
/// </summary>
[Category("Consumer")]
public sealed class ConvenienceApiTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task ProducerBuilder_WithBootstrapServers_ProducesSuccessfully()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "shortcut-key",
            Value = "shortcut-value"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task ConsumerBuilder_SubscribeTo_ConsumesSuccessfully()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        string groupId = $"shortcut-consumer-{Guid.NewGuid():N}";
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .SubscribeTo(topic)
            .BuildAsync();

        // Start consuming in background (default offset is Latest, so produce after consumer joins)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? received = null;
        var consumeTask = Task.Run(async () =>
        {
            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                received = msg;
                break;
            }
        });

        // Assignment is published before the default Latest offsets are resolved. Wait for
        // positions too, otherwise producing here can race offset initialization and be skipped.
        await WaitForConditionAsync(
            () => consumer.Assignment.Count > 0
                  && consumer.Assignment.All(partition => consumer.GetPosition(partition) is not null),
            TimeSpan.FromSeconds(30));

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        await consumeTask;

        await Assert.That(received).IsNotNull();
        await Assert.That(received!.Value.Value).IsEqualTo("value");
    }

    [Test]
    public async Task TopicProducer_BuildForTopic_SimplifiesTopicBoundProduction()
    {
        // Using BuildForTopic for applications that only produce to one topic
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> topicProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildForTopicAsync(topic);

        RecordMetadata metadata = await topicProducer.ProduceAsync("topic-bound-key", "topic-bound-value", CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task TopicProducer_ForTopic_CreatesTopicBoundFromExistingProducer()
    {
        // Using ForTopic to create topic-specific producers from a shared producer
        string topic1 = await KafkaContainer.CreateTestTopicAsync();
        string topic2 = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> baseProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        ITopicProducer<string, string> topic1Producer = baseProducer.ForTopic(topic1);
        ITopicProducer<string, string> topic2Producer = baseProducer.ForTopic(topic2);

        RecordMetadata meta1 = await topic1Producer.ProduceAsync("key1", "value1", CancellationToken.None);
        RecordMetadata meta2 = await topic2Producer.ProduceAsync("key2", "value2", CancellationToken.None);

        await Assert.That(meta1.Topic).IsEqualTo(topic1);
        await Assert.That(meta2.Topic).IsEqualTo(topic2);
    }

    [Test]
    public async Task TopicProducer_ProduceAllAsync_BatchProduction()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> topicProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildForTopicAsync(topic);

        var messages = Enumerable.Range(0, 10)
            .Select(i => ($"key-{i}" as string, $"value-{i}" as string))
            .Cast<(string? Key, string Value)>()
            .ToList();

        RecordMetadata[] results = await topicProducer.ProduceAllAsync(messages);

        await Assert.That(results).Count().IsEqualTo(10);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task TopicProducer_SendFireAndForget_WithFlush()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using ITopicProducer<string, string> topicProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildForTopicAsync(topic);

        // Fire-and-forget through topic producer
        await topicProducer.ProduceAsync("fire-key", "fire-value");
        await topicProducer.FlushWithTimeoutAsync();

        // Verify by consuming
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"fire-forget-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("fire-key");
        await Assert.That(result.Value.Value).IsEqualTo("fire-value");
    }

    [Test]
    public async Task ProducerMessage_Init_TopicAndValueOnly()
    {
        // Simplest message creation - no key
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var message = new ProducerMessage<string, string> { Topic = topic, Value = "keyless-value" };
        RecordMetadata metadata = await producer.ProduceAsync(message, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"keyless-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsNull();
        await Assert.That(result.Value.Value).IsEqualTo("keyless-value");
    }

    [Test]
    public async Task ProducerMessage_Init_WithKeyAndValue()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var message = new ProducerMessage<string, string> { Topic = topic, Key = "my-key", Value = "my-value" };
        RecordMetadata metadata = await producer.ProduceAsync(message, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"kv-create-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("my-key");
        await Assert.That(result.Value.Value).IsEqualTo("my-value");
    }

    [Test]
    public async Task ProducerMessage_Init_WithHeaders()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var headers = new Headers { { "source", "test" } };
        var message = new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = headers
        };
        await producer.FireAsync(message);

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"headers-create-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Headers.Count).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task ProducerPreset_ForHighThroughput_ProducesAndConsumesCorrectly()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .ForHighThroughput()
            .UseGzipCompression() // Override LZ4 (requires separate codec package) with built-in Gzip
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var pendingTasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < 50; i++)
        {
            pendingTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"ht-key-{i}",
                Value = $"ht-value-{i}"
            }, CancellationToken.None));
        }

        foreach (ValueTask<RecordMetadata> task in pendingTasks)
        {
            RecordMetadata meta = await task;
            await Assert.That(meta.Offset).IsGreaterThanOrEqualTo(0);
        }

        // Consume all
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"ht-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .ForHighThroughput()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 50)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(50);
    }

    [Test]
    public async Task ProducerPreset_ForLowLatency_ProducesImmediately()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .ForLowLatency()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "low-latency",
            Value = "fast-message"
        }, CancellationToken.None);
        sw.Stop();

        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
        // Low latency preset should complete quickly (no batching delay)
        // Allow generous timeout for test environments
        await Assert.That(sw.ElapsedMilliseconds).IsLessThan(10_000);
    }

    [Test]
    public async Task ProducerPreset_ForReliability_IdempotentProduction()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .ForReliability()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "reliable",
            Value = "guaranteed-delivery"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task ProduceAsync_TopicKeyValueOverload_SimpleUsage()
    {
        // Simplest ProduceAsync overload without ProducerMessage
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(topic, "simple-key", "simple-value", CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"simple-overload-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("simple-key");
        await Assert.That(result.Value.Value).IsEqualTo("simple-value");
    }

    [Test]
    public async Task ConsumerBuilder_SubscribeTo_SubscribesDuringBuild()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "pre-subscribe",
            Value = "subscribed-at-build"
        }, CancellationToken.None);

        // SubscribeTo at build time
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"subscribe-to-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .SubscribeTo(topic)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Should already be subscribed - no need to call Subscribe()
        await Assert.That(consumer.Subscription).Contains(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("subscribed-at-build");
    }

    [Test]
    public async Task ProduceAllAsync_TupleOverload_BatchProduction()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var messages = Enumerable.Range(0, 10)
            .Select(i => ($"key-{i}" as string, $"value-{i}" as string))
            .Cast<(string? Key, string Value)>()
            .ToList();

        RecordMetadata[] results = await producer.ProduceAllAsync(topic, messages);

        await Assert.That(results).Count().IsEqualTo(10);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
        }
    }

    [Test]
    public async Task Headers_FluentApi_BuildHeaders()
    {
        // Test the fluent Headers API
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        Headers headers = Headers.Create()
            .Add("content-type", "application/json")
            .Add("version", "1.0")
            .AddIfNotNull("optional", "present")
            .AddIfNotNull("absent", null)
            .AddIfNotNullOrEmpty("empty", "")
            .AddIfNotNullOrEmpty("notempty", "has-value");

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "fluent-headers",
            Value = "payload",
            Headers = headers
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"fluent-headers-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();

        IReadOnlyList<Header> consumedHeaders = result!.Value.Headers;
        // content-type, version, optional, notempty = 4 headers (absent and empty should be filtered)
        // Count may be higher due to injected tracing headers (e.g. traceparent)
        await Assert.That(consumedHeaders.Count).IsGreaterThanOrEqualTo(4);
        Header contentType = consumedHeaders.First(h => h.Key == "content-type");
        await Assert.That(contentType.GetValueAsString()).IsEqualTo("application/json");
        Header notempty = consumedHeaders.First(h => h.Key == "notempty");
        await Assert.That(notempty.GetValueAsString()).IsEqualTo("has-value");
    }
}
