using System.Buffers;
using Avro.Generic;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.Serialization;
using Dekaf.Serialization.Routing;
using Dekaf.ShareConsumer;
using Dekaf.Streams;
using AvroSchema = Avro.Schema;

namespace Dekaf.Tests.Integration;

[Category("Serialization")]
[Timeout(120_000)]
[ClassDataSource<KafkaWithAssociationSchemaRegistryContainer>(Shared = SharedType.PerTestSession)]
public sealed class SchemaIdentityFramingIntegrationTests(
    KafkaWithAssociationSchemaRegistryContainer testInfra)
{
    private const string AvroSchemaText = """
        {
            "type": "record",
            "name": "IdentityRecord",
            "namespace": "test",
            "fields": [
                { "name": "id", "type": "int" },
                { "name": "name", "type": "string" }
            ]
        }
        """;

    private const string JsonSchemaText = """
        {
            "type": "object",
            "properties": {
                "OrderId": { "type": "integer" },
                "CustomerName": { "type": "string" },
                "Amount": { "type": "number" }
            },
            "required": ["OrderId", "CustomerName", "Amount"]
        }
        """;

    [Test]
    public async Task Avro_HeaderFraming_RoundTripsAfterDatumReaderEviction(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using SchemaRegistryClient registry = CreateRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig { SchemaIdStrategy = SchemaIdSerializerStrategy.Header });
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(AvroSchemaText);
        var record = new GenericRecord(schema);
        record.Add("id", 84);
        record.Add("name", "Cache Churn");
        var headers = new Headers();
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, new SerializationContext
        {
            Topic = topic,
            Component = SerializationComponent.Value,
            Headers = headers
        });

        // Topic names only scope the local GUID cache in this no-rules path. No extra
        // Kafka topics or Schema Registry subjects are needed to exercise eviction.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < 1100; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                GenericRecord value = deserializer.Deserialize(buffer.WrittenMemory, new SerializationContext
                {
                    Topic = $"{topic}-churn-{i}",
                    Component = SerializationComponent.Value,
                    Headers = headers
                });
                await Assert.That((int)value["id"]).IsEqualTo(84);
                await Assert.That((string)value["name"]).IsEqualTo("Cache Churn");
            }
        }

        await using IKafkaProducer<string, GenericRecord> producer = await Kafka.CreateProducer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "churn", record, cancellationToken);
        await using IKafkaConsumer<string, GenericRecord> consumer = await Kafka.CreateConsumer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"avro-header-churn-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(deserializer)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, GenericRecord> message in consumer.ConsumeAsync(timeout.Token))
        {
            await Assert.That((int)message.Value["id"]).IsEqualTo(84);
            await Assert.That((string)message.Value["name"]).IsEqualTo("Cache Churn");
            await AssertIdentityHeaderAsync(message.Headers);
            return;
        }

        Assert.Fail("No Avro record was consumed after datum-reader eviction.");
    }

    [Test]
    public async Task Avro_RoutedExplicitIdHeaderFraming_RoundTripsWithoutCallerHeaders(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using SchemaRegistryClient registry = CreateRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            $"{topic}-value",
            new Schema { SchemaType = SchemaType.Avro, SchemaString = AvroSchemaText },
            cancellationToken);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig
            {
                UseSchemaId = schemaId,
                AutoRegisterSchemas = false,
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                AsyncSubjectNameStrategy = TopicComponentAsyncSubjectNameStrategy.Instance,
                RuleExecutor = PassThroughSchemaRegistryRuleExecutor.Instance
            });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(AvroSchemaText);
        var record = new GenericRecord(schema);
        record.Add("id", 84);
        record.Add("name", "Header Integration");
        TopicRoutingSerializer<GenericRecord> routingSerializer = new TopicRoutingSerializer<GenericRecord>()
            .Register(topic, serializer)
            .Freeze();

        await using IKafkaProducer<string, GenericRecord> producer = await Kafka.CreateProducer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(routingSerializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "header", record, cancellationToken);

        await using IKafkaConsumer<string, GenericRecord> consumer = await Kafka.CreateConsumer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"avro-header-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(new RecordHeaderDeserializerDecorator<GenericRecord>(deserializer))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, GenericRecord> message in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That((int)message.Value["id"]!).IsEqualTo(84);
            await AssertIdentityHeaderAsync(message.Headers);
            return;
        }

        Assert.Fail("No Avro Schema Registry record was consumed.");
    }

    [Test]
    public async Task Json_ExplicitIdHeaderFraming_RoundTripsWithoutCallerHeaders(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using SchemaRegistryClient registry = CreateRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            $"{topic}-value",
            new Schema { SchemaType = SchemaType.Json, SchemaString = JsonSchemaText },
            cancellationToken);
        var order = new TestOrder
        {
            OrderId = 5005,
            CustomerName = "Header",
            Amount = 15.75m
        };

        await using IKafkaProducer<string, TestOrder> producer = await Kafka.CreateProducer<string, TestOrder>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .UseJsonSchemaRegistry(
                registry,
                JsonSchemaText,
                JsonSchemaRegistryIntegrationJsonContext.Default.TestOrder,
                new JsonSchemaSerializerConfig
                {
                    UseSchemaId = schemaId,
                    AutoRegisterSchemas = false,
                    SchemaIdStrategy = SchemaIdSerializerStrategy.Header
                })
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "header", order, cancellationToken);

        await using IKafkaConsumer<string, TestOrder> consumer = await Kafka.CreateConsumer<string, TestOrder>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"json-header-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .UseJsonSchemaRegistry(
                registry,
                JsonSchemaRegistryIntegrationJsonContext.Default.TestOrder,
                new SchemaRegistryDeserializerConfig
                {
                    SchemaIdStrategy = SchemaIdDeserializerStrategy.Header
                })
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, TestOrder> message in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That(message.Value.OrderId).IsEqualTo(order.OrderId);
            await AssertIdentityHeaderAsync(message.Headers);
            return;
        }

        Assert.Fail("No JSON Schema Registry record was consumed.");
    }

    [Test]
    public async Task StreamsSerdes_HeaderFraming_RoundTripsWindowedKeysAndValues(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using SchemaRegistryClient producerRegistry = CreateRegistryClient();
        using SchemaRegistryClient consumerRegistry = CreateRegistryClient();
        await using var serializer = new JsonSchemaRegistrySerializer<TestOrder>(
            producerRegistry,
            JsonSchemaText,
            JsonSchemaRegistryIntegrationJsonContext.Default.TestOrder,
            new JsonSchemaSerializerConfig { SchemaIdStrategy = SchemaIdSerializerStrategy.Header });
        await using var deserializer = new JsonSchemaRegistryDeserializer<TestOrder>(
            consumerRegistry,
            JsonSchemaRegistryIntegrationJsonContext.Default.TestOrder);
        ISerde<TestOrder> orders = Serde.Create(serializer, deserializer);
        ISerde<Windowed<TestOrder>> windowedOrders = WindowedSerde.Create(orders, TimeSpan.FromSeconds(1));
        var key = new TestOrder { OrderId = 7, CustomerName = "Key", Amount = 1.5m };
        var value = new TestOrder { OrderId = 8, CustomerName = "Value", Amount = 2.5m };

        await using IKafkaProducer<Windowed<TestOrder>, TestOrder> producer = await Kafka.CreateProducer<Windowed<TestOrder>, TestOrder>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithKeySerializer(windowedOrders)
            .WithValueSerializer(orders)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, new Windowed<TestOrder>(key, 5_000, 6_000), value, cancellationToken);

        await using IKafkaConsumer<Windowed<TestOrder>, TestOrder> consumer = await Kafka.CreateConsumer<Windowed<TestOrder>, TestOrder>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"streams-serde-header-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(windowedOrders)
            .WithValueDeserializer(orders)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<Windowed<TestOrder>, TestOrder> message in consumer.ConsumeAsync(timeout.Token))
        {
            await Assert.That(message.Key.Key.OrderId).IsEqualTo(7);
            await Assert.That(message.Key.Start).IsEqualTo(5_000);
            await Assert.That(message.Key.End).IsEqualTo(6_000);
            await Assert.That(message.Value.OrderId).IsEqualTo(8);
            await AssertIdentityHeaderAsync(message.Headers);
            return;
        }

        Assert.Fail("No windowed Schema Registry record was consumed.");
    }

    [Test]
    public async Task AvroPoco_GuidWarmup_AllowsSynchronousBatchConsumption(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using SchemaRegistryClient registry = CreateRegistryClient();
        var context = new SerializationContext
        {
            Topic = topic,
            Component = SerializationComponent.Value
        };
        await using AvroPocoSchemaRegistrySerializer<BatchIdentityRecord, BatchIdentityRecord.AvroCodec> serializer = BatchIdentityRecord.CreateAvroSerializer(
            registry,
            new AvroSerializerConfig
            {
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        int schemaId = await serializer.WarmupAsync(topic, cancellationToken: cancellationToken);
        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync(
            $"{topic}-value",
            "latest",
            cancellationToken);
        await Assert.That(registered.Id).IsEqualTo(schemaId);
        var schemaGuid = Guid.Parse(registered.Guid!);
        await using AvroPocoSchemaRegistryDeserializer<BatchIdentityRecord, BatchIdentityRecord.AvroCodec> deserializer = BatchIdentityRecord.CreateAvroDeserializer(
            registry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header
            });
        await deserializer.WarmupAsync(schemaGuid, context, cancellationToken);

        await using IKafkaProducer<string, BatchIdentityRecord> producer = await Kafka.CreateProducer<string, BatchIdentityRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(
            topic,
            "batch",
            new BatchIdentityRecord { Id = 91, Name = "batch-guid" },
            cancellationToken);

        await using IKafkaConsumer<string, BatchIdentityRecord> consumer = await Kafka.CreateConsumer<string, BatchIdentityRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"avro-poco-batch-header-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(deserializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeBatch<string, BatchIdentityRecord>> batches = consumer.ConsumeBatchAsync(cancellation.Token).GetAsyncEnumerator(cancellationToken);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ConsumeResult<string, BatchIdentityRecord> consumed = batches.Current.Single();
        await Assert.That(consumed.Value.Id).IsEqualTo(91);
        await Assert.That(consumed.Value.Name).IsEqualTo("batch-guid");
    }

    [Test]
    [Arguments(SchemaIdDeserializerStrategy.Header)]
    [Arguments(SchemaIdDeserializerStrategy.Dual)]
    public async Task AvroPoco_GuidHeader_ColdShareConsumerRoundTrips(
        SchemaIdDeserializerStrategy strategy,
        CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using SchemaRegistryClient producerRegistry = CreateRegistryClient();
        using SchemaRegistryClient consumerRegistry = CreateRegistryClient();
        await using AvroPocoSchemaRegistrySerializer<BatchIdentityRecord, BatchIdentityRecord.AvroCodec> serializer = BatchIdentityRecord.CreateAvroSerializer(
            producerRegistry,
            new AvroSerializerConfig
            {
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        await using AvroPocoSchemaRegistryDeserializer<BatchIdentityRecord, BatchIdentityRecord.AvroCodec> deserializer = BatchIdentityRecord.CreateAvroDeserializer(
            consumerRegistry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = strategy
            });

        await using IKafkaProducer<string, BatchIdentityRecord> producer = await Kafka.CreateProducer<string, BatchIdentityRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await using IKafkaShareConsumer<string, BatchIdentityRecord> consumer = await Kafka.CreateShareConsumer<string, BatchIdentityRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"avro-poco-share-guid-{strategy}-{Guid.NewGuid():N}")
            .WithValueDeserializer(new RecordHeaderDeserializerDecorator<BatchIdentityRecord>(deserializer))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        await PrimeShareConsumerAsync(consumer);

        await producer.ProduceAsync(
            topic,
            "share-guid",
            new BatchIdentityRecord { Id = 92, Name = "cold-share-guid" },
            cancellationToken);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ShareConsumeResult<string, BatchIdentityRecord> consumed in consumer.PollAsync(cancellation.Token))
        {
            await Assert.That(consumed.Value.Id).IsEqualTo(92);
            await Assert.That(consumed.Value.Name).IsEqualTo("cold-share-guid");
            await AssertIdentityHeaderAsync(consumed.Headers);
            return;
        }

        Assert.Fail("No Avro POCO share-consumer record was consumed.");
    }

    private SchemaRegistryClient CreateRegistryClient()
    {
        return new(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
    }

    private sealed class RecordHeaderDeserializerDecorator<T>(IDeserializer<T> inner) :
        IDeserializer<T>,
        IAsyncDeserializerPreparer<T>,
        IAsyncDeserializerPreparationRequirement,
        IRecordHeaderDeserializer
    {
        bool IRecordHeaderDeserializer.ConsumesRecordHeaders => true;

        bool IAsyncDeserializerPreparationRequirement.RequiresPreparation =>
            inner is IAsyncDeserializerPreparer<T>
            && inner is not IAsyncDeserializerPreparationRequirement { RequiresPreparation: false };

        public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return inner.Deserialize(data, context);
        }

        bool IAsyncDeserializerPreparer<T>.TryDeserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            out T value)
        {
            if (inner is IAsyncDeserializerPreparer<T> preparer)
            {
                return preparer.TryDeserialize(data, context, out value);
            }

            value = inner.Deserialize(data, context);
            return true;
        }

        ValueTask IAsyncDeserializerPreparer<T>.PrepareAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken)
        {
            return inner is IAsyncDeserializerPreparer<T> preparer
                ? preparer.PrepareAsync(data, context, cancellationToken)
                : default;
        }
    }

    private static async Task PrimeShareConsumerAsync<TKey, TValue>(
        IKafkaShareConsumer<TKey, TValue> consumer)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task polling = PollUntilCanceledAsync(consumer, cancellation.Token);

        while (consumer.MemberId is null || consumer.Assignment.Count == 0)
        {
            await Task.Delay(100, cancellation.Token);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation.Token);
        await cancellation.CancelAsync();
        await polling;
    }

    private static async Task PollUntilCanceledAsync<TKey, TValue>(
        IKafkaShareConsumer<TKey, TValue> consumer,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (ShareConsumeResult<TKey, TValue> _ in consumer.PollAsync(cancellationToken))
            {
                continue;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }

    private static async Task AssertIdentityHeaderAsync(IReadOnlyList<Dekaf.Serialization.Header> headers)
    {
        await Assert.That(headers.Count).IsGreaterThan(0);
        Dekaf.Serialization.Header? identityHeader = null;
        for (int index = headers.Count - 1; index >= 0; index--)
        {
            if (headers[index].Key == SchemaIdentityHeaderNames.Value)
            {
                identityHeader = headers[index];
                break;
            }
        }

        await Assert.That(identityHeader).IsNotNull();
        await Assert.That(identityHeader!.Value.Value.Length).IsEqualTo(17);
    }
}

[AvroRecord(Name = "BatchIdentityRecord", Namespace = "Dekaf.Tests")]
internal sealed partial class BatchIdentityRecord
{
    [AvroField(Name = "id", Order = 0)]
    public int Id
    {
        get; init;
    }

    [AvroField(Name = "name", Order = 1)]
    public required string Name
    {
        get; init;
    }
}

internal sealed class TopicComponentAsyncSubjectNameStrategy : IAsyncSubjectNameStrategy
{
    internal static TopicComponentAsyncSubjectNameStrategy Instance
    {
        get;
    } = new();

    public ValueTask<string> GetSubjectNameAsync(
        string topic,
        string? recordType,
        bool isKey,
        CancellationToken cancellationToken = default)
    {
        return new($"{topic}-{(isKey ? "key" : "value")}");
    }
}

internal sealed class PassThroughSchemaRegistryRuleExecutor : ISchemaRegistryRuleExecutor
{
    internal static PassThroughSchemaRegistryRuleExecutor Instance
    {
        get;
    } = new();

    public ReadOnlyMemory<byte> TransformSerializedPayload(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleContext context)
    {
        return payload;
    }

    public ReadOnlyMemory<byte> TransformDeserializedPayload(
        ReadOnlyMemory<byte> payload,
        SchemaRegistryRuleContext context)
    {
        return payload;
    }
}
