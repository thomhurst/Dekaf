using System.Buffers;
using System.Reflection;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

// Issue #4819: every produce entry point rejects a null, empty or whitespace topic with
// ArgumentException before interceptors or serializers run, so a Schema Registry serializer
// never derives a subject such as "-value" from it.
public sealed class ProducerTopicValidationTests
{
    public static IEnumerable<Func<string?>> InvalidTopics()
    {
        yield return () => null;
        yield return () => "";
        yield return () => "   ";
        yield return () => "\t";
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task ProduceAsync_Message_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();

        Assert.Throws<ArgumentException>(() => _ = harness.Producer.ProduceAsync(Message(topic)));

        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task ProduceAsync_Fields_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();

        Assert.Throws<ArgumentException>(() => _ = harness.Producer.ProduceAsync(topic!, "key", "value"));

        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task ProduceAsync_Fields_WithInterceptor_InvalidTopic_ThrowsBeforeInterceptor(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync(withInterceptor: true);

        Assert.Throws<ArgumentException>(() => _ = harness.Producer.ProduceAsync(topic!, "key", "value"));

        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task FireAsync_Message_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();

        Assert.Throws<ArgumentException>(() => _ = harness.Producer.FireAsync(Message(topic)));

        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task FireAsync_Fields_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();

        Assert.Throws<ArgumentException>(() => _ = harness.Producer.FireAsync(topic!, "key", "value"));

        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task FireAsync_WithDeliveryHandler_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();
        int handlerCalls = 0;

        Assert.Throws<ArgumentException>(() =>
            _ = harness.Producer.FireAsync(Message(topic), (_, _) => handlerCalls++));

        await Assert.That(handlerCalls).IsEqualTo(0);
        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task FireAsync_FastPathWithDeliveryHandler_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();
        IProducerFastPath<string, string> fastPath = harness.Producer;
        int handlerCalls = 0;

        Assert.Throws<ArgumentException>(() => _ = fastPath.FireAsync(
            topic!, "key", "value", headers: null, partition: null, timestamp: null, (_, _) => handlerCalls++));

        await Assert.That(handlerCalls).IsEqualTo(0);
        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task ProduceAllAsync_Topic_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();

        await Assert.That(async () => await harness.Producer.ProduceAllAsync(topic!, [("key", "value")]))
            .Throws<ArgumentException>();

        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task ProduceAllAsync_FastPath_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();
        IProducerFastPath<string, string> fastPath = harness.Producer;

        await Assert.That(async () => await fastPath.ProduceAllAsync(
                topic!, [new TopicProducerMessage<string, string> { Key = "key", Value = "value" }], CancellationToken.None))
            .Throws<ArgumentException>();

        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task ProduceAllAsync_Messages_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();

        await Assert.That(async () => await harness.Producer.ProduceAllAsync([Message(topic)]))
            .Throws<ArgumentException>();

        await harness.AssertNothingRanAsync();
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task TransactionProduceAsync_InvalidTopic_ThrowsBeforeSerialization(string? topic)
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync();
        var transaction = new Transaction<string, string>(harness.Producer);

        await Assert.That(async () => await transaction.ProduceAsync(Message(topic)))
            .Throws<ArgumentException>();
        await Assert.That(async () => await transaction.ProduceAsync(topic!, "key", "value"))
            .Throws<ArgumentException>();

        await harness.AssertNothingRanAsync();
    }

    [Test]
    public async Task ProduceAsync_InterceptorEmptiesTopic_ThrowsBeforeSerialization()
    {
        await using ProducerHarness harness = await ProducerHarness.CreateAsync(
            withInterceptor: true, rewriteTopicTo: "");

        Assert.Throws<ArgumentException>(() => _ = harness.Producer.ProduceAsync(Message("valid-topic")));

        await Assert.That(harness.Interceptor!.Calls).IsEqualTo(1);
        await Assert.That(harness.Serializer.PrepareCalls).IsEqualTo(0);
        await Assert.That(harness.Serializer.SerializeCalls).IsEqualTo(0);
    }

    private static ProducerMessage<string, string> Message(string? topic)
    {
        return new ProducerMessage<string, string> { Topic = topic!, Key = "key", Value = "value" };
    }

    private sealed class ProducerHarness : IAsyncDisposable
    {
        private ProducerHarness(KafkaProducer<string, string> producer, CountingSerializer serializer, CountingInterceptor? interceptor)
        {
            Producer = producer;
            Serializer = serializer;
            Interceptor = interceptor;
        }

        public KafkaProducer<string, string> Producer
        {
            get;
        }

        public CountingSerializer Serializer
        {
            get;
        }

        public CountingInterceptor? Interceptor
        {
            get;
        }

        public static async Task<ProducerHarness> CreateAsync(bool withInterceptor = false, string? rewriteTopicTo = null)
        {
            var serializer = new CountingSerializer();
            CountingInterceptor? interceptor = withInterceptor ? new CountingInterceptor(rewriteTopicTo) : null;
            ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
                .WithBootstrapServers("localhost:9092")
                .WithClientId("topic-validation-test")
                .WithRequestTimeout(TimeSpan.FromMilliseconds(500))
                .WithDeliveryTimeout(TimeSpan.FromSeconds(1))
                .WithCloseTimeout(TimeSpan.FromSeconds(1))
                .WithKeySerializer(serializer)
                .WithValueSerializer(serializer);
            if (interceptor is not null)
            {
                builder = builder.AddInterceptor(interceptor);
            }

            var producer = (KafkaProducer<string, string>)builder.Build();

            // No broker: stop the background loops and mark the producer initialized so a produce
            // would otherwise reach the serializers instead of the not-initialized guard.
            await producer.StopSenderLoopsForTestingAsync();
            typeof(KafkaProducer<string, string>)
                .GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(producer, true);

            return new ProducerHarness(producer, serializer, interceptor);
        }

        public async Task AssertNothingRanAsync()
        {
            await Assert.That(Serializer.PrepareCalls).IsEqualTo(0);
            await Assert.That(Serializer.SerializeCalls).IsEqualTo(0);
            if (Interceptor is not null)
            {
                await Assert.That(Interceptor.Calls).IsEqualTo(0);
            }
        }

        public ValueTask DisposeAsync()
        {
            return Producer.DisposeAsync();
        }
    }

    // Stands in for a Schema Registry serializer: PrepareAsync is where it would look up or
    // register the subject derived from the topic.
    private sealed class CountingSerializer : ISerializer<string>, IAsyncSerializerPreparer<string>
    {
        private int _prepareCalls;
        private int _serializeCalls;

        public int PrepareCalls => Volatile.Read(ref _prepareCalls);

        public int SerializeCalls => Volatile.Read(ref _serializeCalls);

        public ValueTask PrepareAsync(string value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _prepareCalls);
            return default;
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            Interlocked.Increment(ref _serializeCalls);
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class CountingInterceptor(string? rewriteTopicTo) : IProducerInterceptor<string, string>
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ProducerMessage<string, string> OnSend(ProducerMessage<string, string> message)
        {
            Interlocked.Increment(ref _calls);
            return rewriteTopicTo is null ? message : message with
            {
                Topic = rewriteTopicTo
            };
        }

        public void OnAcknowledgement(RecordMetadata metadata, Exception? exception)
        {
        }
    }
}
