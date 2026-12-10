using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.SchemaRegistry.ProtobufNet;
using Dekaf.Tests.Integration.Protos;
using ProtoBuf;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for protobuf-net contract serialization against a real Schema Registry.
/// </summary>
[Category("Serialization")]
[Timeout(120_000)]
[ClassDataSource<KafkaWithSchemaRegistryContainer>(Shared = SharedType.PerTestSession)]
public sealed class ProtobufNetSchemaRegistryIntegrationTests(KafkaWithSchemaRegistryContainer testInfra)
{
    [Test]
    public async Task ProtobufNetProducer_RegistersSchema_AndIsReadableByProtobufNetAndGoogleConsumers(
        CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using var registry = new SchemaRegistryClient(new SchemaRegistryConfig { Url = testInfra.RegistryUrl });
        var person = new ProtobufNetPerson { Id = 17, Name = "Ada", Email = "ada@example.com" };

        await using (IKafkaProducer<string, ProtobufNetPerson> producer = await Kafka.CreateProducer<string, ProtobufNetPerson>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .UseProtobufNetSchemaRegistry(registry)
            .BuildAsync(cancellationToken))
        {
            await producer.ProduceAsync(new ProducerMessage<string, ProtobufNetPerson>
            {
                Topic = topic,
                Key = "person",
                Value = person
            }, cancellationToken);
        }

        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync(
            $"{topic}-value",
            cancellationToken: cancellationToken);
        await Assert.That(registered.Schema.SchemaType).IsEqualTo(SchemaType.Protobuf);
        await Assert.That(registered.Schema.SchemaString).Contains("message ProtobufNetPerson");

        ProtobufNetPerson protobufNetResult = await ConsumeOneAsync<ProtobufNetPerson>(
            topic,
            builder => builder.UseProtobufNetSchemaRegistry(registry),
            cancellationToken);
        await Assert.That(protobufNetResult.Id).IsEqualTo(17);
        await Assert.That(protobufNetResult.Name).IsEqualTo("Ada");
        await Assert.That(protobufNetResult.Email).IsEqualTo("ada@example.com");

        TestPerson googleResult = await ConsumeOneAsync<TestPerson>(
            topic,
            builder => builder.UseProtobufSchemaRegistry(registry),
            cancellationToken);
        await Assert.That(googleResult.Id).IsEqualTo(17);
        await Assert.That(googleResult.Name).IsEqualTo("Ada");
        await Assert.That(googleResult.Email).IsEqualTo("ada@example.com");
    }

    [Test]
    public async Task GoogleProtobufProducer_IsReadableByProtobufNetConsumer(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using var registry = new SchemaRegistryClient(new SchemaRegistryConfig { Url = testInfra.RegistryUrl });

        await using (IKafkaProducer<string, TestPerson> producer = await Kafka.CreateProducer<string, TestPerson>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .UseProtobufSchemaRegistry(registry)
            .BuildAsync(cancellationToken))
        {
            await producer.ProduceAsync(new ProducerMessage<string, TestPerson>
            {
                Topic = topic,
                Key = "person",
                Value = new TestPerson { Id = 23, Name = "Grace", Email = "grace@example.com" }
            }, cancellationToken);
        }

        ProtobufNetPerson result = await ConsumeOneAsync<ProtobufNetPerson>(
            topic,
            builder => builder.UseProtobufNetSchemaRegistry(registry),
            cancellationToken);

        await Assert.That(result.Id).IsEqualTo(23);
        await Assert.That(result.Name).IsEqualTo("Grace");
        await Assert.That(result.Email).IsEqualTo("grace@example.com");
    }

    private async Task<TValue> ConsumeOneAsync<TValue>(
        string topic,
        Func<ConsumerBuilder<string, TValue>, ConsumerBuilder<string, TValue>> configure,
        CancellationToken cancellationToken)
    {
        ConsumerBuilder<string, TValue> builder = Kafka.CreateConsumer<string, TValue>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"protobuf-net-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory());
        await using IKafkaConsumer<string, TValue> consumer = await configure(builder).BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        await foreach (ConsumeResult<string, TValue> message in consumer.ConsumeAsync(cancellationToken))
        {
            return message.Value;
        }

        throw new InvalidOperationException($"No message was consumed from {topic}.");
    }
}

/// <summary>
/// protobuf-net contract that matches <see cref="TestPerson" /> on the wire.
/// </summary>
[ProtoContract]
public sealed class ProtobufNetPerson
{
    [ProtoMember(1)]
    public int Id
    {
        get; set;
    }

    [ProtoMember(2)]
    public string? Name
    {
        get; set;
    }

    [ProtoMember(3)]
    public string? Email
    {
        get; set;
    }
}
