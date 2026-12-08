using System.Buffers;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Serialization.Routing;
using Dekaf.Streams;
using Dekaf.Testing;
using Dekaf.Tests.Unit.SchemaRegistry;

namespace Dekaf.Tests.Unit.Streams;

public sealed class StreamsSerdeHeaderTests
{
    private const string OrderSchema = """{"type":"object","properties":{"Id":{"type":"integer"}},"required":["Id"]}""";

    private static readonly TimeSpan s_windowSize = TimeSpan.FromSeconds(1);

    [Test]
    public async Task SerdeCreate_ReadsHeaderFramedKeysAndValues()
    {
        using var registry = new MockSchemaRegistryClient();
        ISerde<Order> orders = CreateOrderSerde(registry, SchemaIdSerializerStrategy.Header);

        ConsumeResult<Order, Order> result = await RoundTripAsync(orders, orders, new Order(7), new Order(8));

        await Assert.That(result.Key).IsEqualTo(new Order(7));
        await Assert.That(result.Value).IsEqualTo(new Order(8));
    }

    [Test]
    public async Task WindowedSerde_ReadsHeaderFramedKeys()
    {
        using var registry = new MockSchemaRegistryClient();
        ISerde<Windowed<Order>> windowed = WindowedSerde.Create(
            CreateOrderSerde(registry, SchemaIdSerializerStrategy.Header),
            s_windowSize);
        var key = new Windowed<Order>(new Order(7), 5_000, 6_000);

        ConsumeResult<Windowed<Order>, string> result = await RoundTripAsync(windowed, Serializers.String, key, "v");

        await Assert.That(result.Key).IsEqualTo(key);
    }

    [Test]
    public async Task CustomHeaderDeserializer_ReceivesHeaders()
    {
        var inner = new HeaderTextSerde(readsHeaders: true);
        var key = new Windowed<string>("k", 5_000, 6_000);

        ConsumeResult<string, string> combined =
            await RoundTripAsync(Serde.Create<string>(inner, inner), Serializers.String, "k", "v");
        ConsumeResult<Windowed<string>, string> windowed =
            await RoundTripAsync(WindowedSerde.Create(inner, s_windowSize), Serializers.String, key, "v");

        await Assert.That(combined.Key).IsEqualTo("k:from-header");
        await Assert.That(windowed.Key).IsEqualTo(new Windowed<string>("k:from-header", 5_000, 6_000));
    }

    [Test]
    public async Task SerdesThatDoNotReadHeaders_ReceiveNoHeaders()
    {
        var inner = new HeaderTextSerde(readsHeaders: false);
        ISerde<string> combined = Serde.Create<string>(inner, inner);
        ISerde<Windowed<string>> windowed = WindowedSerde.Create(combined, s_windowSize);

        ConsumeResult<Windowed<string>, string> result =
            await RoundTripAsync(windowed, combined, new Windowed<string>("k", 5_000, 6_000), "v");

        await Assert.That(result.Key.Key).IsEqualTo("k:no-headers");
        await Assert.That(result.Value).IsEqualTo("v:no-headers");
        await Assert.That(RecordHeaderDeserializer.UsesCallerOwnedHeaders(combined)).IsFalse();
        await Assert.That(RecordHeaderDeserializer.UsesCallerOwnedHeaders(windowed)).IsFalse();
        await Assert.That(RecordHeaderRoutingPlan.Create(windowed, combined)).IsNull();
    }

    [Test]
    public async Task SchemaRegistrySerdes_UseIndexedHeadersInsteadOfACollection()
    {
        using var registry = new MockSchemaRegistryClient();
        ISerde<Order> orders = CreateOrderSerde(registry, SchemaIdSerializerStrategy.Header);
        ISerde<Windowed<Order>> windowed = WindowedSerde.Create(orders, s_windowSize);

        // KafkaConsumer adapts a deserializer that needs a Headers collection, and leaves others as they are.
        await Assert.That(RecordHeaderDeserializer.WrapIfNeeded(orders)).IsSameReferenceAs(orders);
        await Assert.That(RecordHeaderDeserializer.WrapIfNeeded(windowed)).IsSameReferenceAs(windowed);

        var plan = RecordHeaderRoutingPlan.Create(windowed, orders);
        await Assert.That(plan).IsNotNull();
        await Assert.That(plan!.NeedsMaterializedHeaders).IsFalse();
        await Assert.That(plan.TryGetSlot(SchemaIdentityHeaderNames.Key, out _)).IsTrue();
        await Assert.That(plan.TryGetSlot(SchemaIdentityHeaderNames.Value, out _)).IsTrue();
    }

    [Test]
    public async Task RoutesRegisteredAfterWrapping_ReadHeaders()
    {
        using var registry = new MockSchemaRegistryClient();
        ISerde<Order> route = CreateOrderSerde(registry, SchemaIdSerializerStrategy.Header);
        var router = new TopicRoutingDeserializer<Order>();
        ISerde<Order> orders = Serde.Create(route, router);
        ISerde<Windowed<Order>> windowed = WindowedSerde.Create(orders, s_windowSize);
        var key = new Windowed<Order>(new Order(7), 5_000, 6_000);

        // The router has no header names while it is wrapped, only after this registration.
        router.Register("t", route).Freeze();
        ConsumeResult<Windowed<Order>, Order> result = await RoundTripAsync(windowed, orders, key, new Order(8));

        await Assert.That(result.Key).IsEqualTo(key);
        await Assert.That(result.Value).IsEqualTo(new Order(8));
        var plan = RecordHeaderRoutingPlan.Create(windowed, orders);
        await Assert.That(plan).IsNotNull();
        await Assert.That(plan!.TryGetSlot(SchemaIdentityHeaderNames.Key, out _)).IsTrue();
        await Assert.That(plan.TryGetSlot(SchemaIdentityHeaderNames.Value, out _)).IsTrue();
    }

    [Test]
    public async Task PrefixOnlySchemaRegistrySerdes_IndexNoHeaders()
    {
        using var registry = new MockSchemaRegistryClient();
        ISerde<Order> orders = CreateOrderSerde(
            registry,
            SchemaIdSerializerStrategy.Prefix,
            SchemaIdDeserializerStrategy.Prefix);
        ISerde<Windowed<Order>> windowed = WindowedSerde.Create(orders, s_windowSize);
        var key = new Windowed<Order>(new Order(7), 5_000, 6_000);

        ConsumeResult<Windowed<Order>, Order> result = await RoundTripAsync(windowed, orders, key, new Order(8));

        await Assert.That(result.Key).IsEqualTo(key);
        await Assert.That(result.Value).IsEqualTo(new Order(8));
        await Assert.That(RecordHeaderRoutingPlan.Create(windowed, orders)).IsNull();
    }

    private static ISerde<Order> CreateOrderSerde(
        MockSchemaRegistryClient registry,
        SchemaIdSerializerStrategy write,
        SchemaIdDeserializerStrategy read = SchemaIdDeserializerStrategy.Dual)
    {
        return Serde.Create(
            new JsonSchemaRegistrySerializer<Order>(
                registry,
                OrderSchema,
                (System.Text.Json.JsonSerializerOptions?)null,
                new JsonSchemaSerializerConfig { SchemaIdStrategy = write }),
            new JsonSchemaRegistryDeserializer<Order>(
                registry,
                (System.Text.Json.JsonSerializerOptions?)null,
                new SchemaRegistryDeserializerConfig { SchemaIdStrategy = read }));
    }

    private static async Task<ConsumeResult<TKey, TValue>> RoundTripAsync<TKey, TValue>(
        ISerde<TKey> keySerde,
        ISerde<TValue> valueSerde,
        TKey key,
        TValue value)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("t", partitionCount: 1);
        await using var producer = new InMemoryProducer<TKey, TValue>(cluster, keySerde, valueSerde);
        await producer.ProduceAsync(new ProducerMessage<TKey, TValue>
        {
            Topic = "t",
            Key = key,
            Value = value,
            Headers = new Headers().Add(HeaderTextSerde.HeaderName, "from-header")
        });

        await using var consumer = new InMemoryConsumer<TKey, TValue>(
            cluster,
            keySerde,
            valueSerde,
            new InMemoryConsumerOptions { GroupId = "g", AutoOffsetReset = AutoOffsetReset.Earliest });
        consumer.Subscribe("t");
        ConsumeResult<TKey, TValue>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(10));
        return result ?? throw new InvalidOperationException("No record was consumed.");
    }

    public sealed record Order(int Id);

    /// <summary>Appends the header it reads to the text, or "no-headers" when it gets no collection.</summary>
    private sealed class HeaderTextSerde(bool readsHeaders) : ISerde<string>, IRecordHeaderDeserializer
    {
        public const string HeaderName = "suffix";

        public bool ConsumesRecordHeaders => readsHeaders;

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            Serializers.String.Serialize(value, ref destination, context);
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            string suffix = context.Headers is { } headers
                ? Encoding.UTF8.GetString(headers.First(static header => header.Key == HeaderName).Value.Span)
                : "no-headers";
            return $"{Encoding.UTF8.GetString(data.Span)}:{suffix}";
        }
    }
}
