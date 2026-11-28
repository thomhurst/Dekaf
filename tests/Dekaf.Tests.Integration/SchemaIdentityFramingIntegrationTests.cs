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
using AvroSchema = Avro.Schema;

namespace Dekaf.Tests.Integration;

[Category("Serialization")]
[NotInParallel]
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
        var topic = await testInfra.CreateTestTopicAsync();
        using var registry = CreateRegistryClient();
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
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < 1100; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var value = deserializer.Deserialize(buffer.WrittenMemory, new SerializationContext
                {
                    Topic = $"{topic}-churn-{i}",
                    Component = SerializationComponent.Value,
                    Headers = headers
                });
                await Assert.That((int)value["id"]).IsEqualTo(84);
                await Assert.That((string)value["name"]).IsEqualTo("Cache Churn");
            }
        }

        await using var producer = await Kafka.CreateProducer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "churn", record, cancellationToken);
        await using var consumer = await Kafka.CreateConsumer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"avro-header-churn-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(deserializer)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await foreach (var message in consumer.ConsumeAsync(timeout.Token))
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
        var topic = await testInfra.CreateTestTopicAsync();
        using var registry = CreateRegistryClient();
        var schemaId = await registry.RegisterSchemaAsync(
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
        var routingSerializer = new TopicRoutingSerializer<GenericRecord>()
            .Register(topic, serializer)
            .Freeze();

        await using var producer = await Kafka.CreateProducer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(routingSerializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "header", record, cancellationToken);

        await using var consumer = await Kafka.CreateConsumer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"avro-header-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(new RecordHeaderDeserializerDecorator<GenericRecord>(deserializer))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (var message in consumer.ConsumeAsync(cts.Token))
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
        var topic = await testInfra.CreateTestTopicAsync();
        using var registry = CreateRegistryClient();
        var schemaId = await registry.RegisterSchemaAsync(
            $"{topic}-value",
            new Schema { SchemaType = SchemaType.Json, SchemaString = JsonSchemaText },
            cancellationToken);
        var order = new TestOrder
        {
            OrderId = 5005,
            CustomerName = "Header",
            Amount = 15.75m
        };

        await using var producer = await Kafka.CreateProducer<string, TestOrder>()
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

        await using var consumer = await Kafka.CreateConsumer<string, TestOrder>()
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

        await foreach (var message in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That(message.Value.OrderId).IsEqualTo(order.OrderId);
            await AssertIdentityHeaderAsync(message.Headers);
            return;
        }

        Assert.Fail("No JSON Schema Registry record was consumed.");
    }

    [Test]
    public async Task AvroPoco_GuidWarmup_AllowsSynchronousBatchConsumption(CancellationToken cancellationToken)
    {
        var topic = await testInfra.CreateTestTopicAsync();
        using var registry = CreateRegistryClient();
        var context = new SerializationContext
        {
            Topic = topic,
            Component = SerializationComponent.Value
        };
        await using var serializer = BatchIdentityRecord.CreateAvroSerializer(
            registry,
            new AvroSerializerConfig
            {
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        var schemaId = await serializer.WarmupAsync(topic, cancellationToken: cancellationToken);
        var registered = await registry.GetSchemaBySubjectAsync(
            $"{topic}-value",
            "latest",
            cancellationToken);
        await Assert.That(registered.Id).IsEqualTo(schemaId);
        var schemaGuid = Guid.Parse(registered.Guid!);
        await using var deserializer = BatchIdentityRecord.CreateAvroDeserializer(
            registry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header
            });
        await deserializer.WarmupAsync(schemaGuid, context, cancellationToken);

        await using var producer = await Kafka.CreateProducer<string, BatchIdentityRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(
            topic,
            "batch",
            new BatchIdentityRecord { Id = 91, Name = "batch-guid" },
            cancellationToken);

        await using var consumer = await Kafka.CreateConsumer<string, BatchIdentityRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"avro-poco-batch-header-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(deserializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var batches = consumer.ConsumeBatchAsync(cancellation.Token).GetAsyncEnumerator(cancellationToken);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        var consumed = batches.Current.Single();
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
        var topic = await testInfra.CreateTestTopicAsync();
        using var producerRegistry = CreateRegistryClient();
        using var consumerRegistry = CreateRegistryClient();
        await using var serializer = BatchIdentityRecord.CreateAvroSerializer(
            producerRegistry,
            new AvroSerializerConfig
            {
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        await using var deserializer = BatchIdentityRecord.CreateAvroDeserializer(
            consumerRegistry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = strategy
            });

        await using var producer = await Kafka.CreateProducer<string, BatchIdentityRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await using var consumer = await Kafka.CreateShareConsumer<string, BatchIdentityRecord>()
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
        await foreach (var consumed in consumer.PollAsync(cancellation.Token))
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
        var polling = PollUntilCanceledAsync(consumer, cancellation.Token);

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
            await foreach (var _ in consumer.PollAsync(cancellationToken))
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
        for (var index = headers.Count - 1; index >= 0; index--)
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
