using System.Buffers;
using System.Buffers.Binary;
using System.Reflection;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaRegistryBuilderTests
{
    private static readonly Schema s_order = new()
    {
        SchemaType = SchemaType.Json,
        SchemaString = """{"title":"Order","type":"integer"}"""
    };

    private static SerializationContext ValueContext(string topic)
    {
        return new SerializationContext { Topic = topic, Component = SerializationComponent.Value };
    }

    [Test]
    public async Task UseSchemaRegistry_FixedSchema_RegistersTopicValue()
    {
        using var registry = new MockSchemaRegistryClient();
        ProducerBuilder<string, byte> builder = Kafka.CreateProducer<string, byte>().UseSchemaRegistry(registry, WriteValue, () => s_order);
        await using SchemaRegistrySerializer<byte> serializer = GetSerializer(builder);

        ReadOnlyMemory<byte> frame = Serialize(serializer, "orders");

        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("orders-value");
        await Assert.That(registered.Schema.SchemaString).IsEqualTo(s_order.SchemaString);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(frame.Span[1..])).IsEqualTo(registered.Id);
    }

    [Test]
    public async Task UseSchemaRegistry_SubjectCallback_SelectsSchemaPerTopic()
    {
        using var registry = new MockSchemaRegistryClient();
        var refund = new Schema { SchemaType = SchemaType.Json, SchemaString = """{"title":"Refund","type":"integer"}""" };
        ProducerBuilder<string, byte> builder = Kafka.CreateProducer<string, byte>().UseSchemaRegistry(registry, WriteValue, subject => subject switch
        {
            "orders-value" => s_order,
            "refunds-value" => refund,
            _ => throw new InvalidOperationException(subject)
        });
        await using SchemaRegistrySerializer<byte> serializer = GetSerializer(builder);

        Serialize(serializer, "orders");
        Serialize(serializer, "refunds");

        await Assert.That((await registry.GetSchemaBySubjectAsync("orders-value")).Schema.SchemaString).IsEqualTo(s_order.SchemaString);
        await Assert.That((await registry.GetSchemaBySubjectAsync("refunds-value")).Schema.SchemaString).IsEqualTo(refund.SchemaString);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task UseSchemaRegistry_LegacyRecordName_AppendsValueSuffix(bool fixedSchema)
    {
        using var registry = new MockSchemaRegistryClient();
        ProducerBuilder<string, byte> builder = Kafka.CreateProducer<string, byte>();
        if (fixedSchema)
        {
            builder.UseSchemaRegistry(registry, WriteValue, () => s_order,
                useLegacySubjectNames: true, subjectNameStrategy: SubjectNameStrategy.RecordName);
        }
        else
        {
            builder.UseSchemaRegistry(registry, WriteValue, _ => s_order,
                useLegacySubjectNames: true, subjectNameStrategy: SubjectNameStrategy.RecordName);
        }

        await using SchemaRegistrySerializer<byte> serializer = GetSerializer(builder);
        Serialize(serializer, "orders");

        await Assert.That(await registry.GetAllSubjectsAsync()).IsEquivalentTo(["Order-value"]);
    }

    [Test]
    public async Task UseSchemaRegistry_CustomStrategyWithoutRegistration_LooksUpExistingSubject()
    {
        using var registry = new MockSchemaRegistryClient();
        await registry.RegisterSchemaAsync("orders-value", s_order);
        int id = await registry.RegisterSchemaAsync("custom/orders/Order/value", s_order);
        ProducerBuilder<string, byte> builder = Kafka.CreateProducer<string, byte>().UseSchemaRegistry(
            registry, WriteValue, _ => s_order, new CustomStrategy(), autoRegisterSchemas: false);
        await using SchemaRegistrySerializer<byte> serializer = GetSerializer(builder);

        ReadOnlyMemory<byte> frame = Serialize(serializer, "orders");

        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(0);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(frame.Span[1..])).IsEqualTo(id);
    }

    [Test]
    public async Task ConsumerBuilders_ForwardResolvedSchemaAndPayload_MemoryPreservesSlice()
    {
        using var registry = new MockSchemaRegistryClient();
        ProducerBuilder<string, byte> producer = Kafka.CreateProducer<string, byte>().UseSchemaRegistry(registry, WriteValue, () => s_order);
        await using SchemaRegistrySerializer<byte> serializer = GetSerializer(producer);
        ReadOnlyMemory<byte> frame = Serialize(serializer, "orders");

        ConsumerBuilder<string, (byte[], Schema)> bytesBuilder = Kafka.CreateConsumer<string, (byte[], Schema)>()
            .UseSchemaRegistry(registry, (payload, schema) => (payload, schema));
        ConsumerBuilder<string, (ReadOnlyMemory<byte>, Schema)> memoryBuilder = Kafka.CreateConsumer<string, (ReadOnlyMemory<byte>, Schema)>()
            .UseSchemaRegistryMemory(registry, (payload, schema) => (payload, schema));
        await using SchemaRegistryDeserializer<(byte[], Schema)> bytesDecoder = GetDeserializer(bytesBuilder);
        await using SchemaRegistryDeserializer<(ReadOnlyMemory<byte>, Schema)> memoryDecoder = GetDeserializer(memoryBuilder);

        (byte[] bytes, Schema bytesSchema) = bytesDecoder.Deserialize(frame, ValueContext("orders"));
        (ReadOnlyMemory<byte> memory, Schema memorySchema) = memoryDecoder.Deserialize(frame, ValueContext("orders"));

        await Assert.That(bytesSchema).IsSameReferenceAs(s_order);
        await Assert.That(memorySchema).IsSameReferenceAs(s_order);
        await Assert.That(bytes).IsEquivalentTo(new byte[] { 42 });
        await Assert.That(memory.Equals(frame[5..])).IsTrue();
    }

    private static void WriteValue(byte value, IBufferWriter<byte> writer)
    {
        writer.Write([value]);
    }

    private static ReadOnlyMemory<byte> Serialize(SchemaRegistrySerializer<byte> serializer, string topic)
    {
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(42, ref buffer, ValueContext(topic));
        return buffer.WrittenMemory;
    }

    private static SchemaRegistrySerializer<byte> GetSerializer(ProducerBuilder<string, byte> builder)
    {
        return GetCodec<SchemaRegistrySerializer<byte>>(builder, "_valueSerializer");
    }

    private static SchemaRegistryDeserializer<T> GetDeserializer<T>(ConsumerBuilder<string, T> builder)
    {
        return GetCodec<SchemaRegistryDeserializer<T>>(builder, "_valueDeserializer");
    }

    private static T GetCodec<T>(object builder, string field)
    {
        return builder.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(builder) is T codec
            ? codec
            : throw new InvalidOperationException($"Expected {field} to contain a {typeof(T).Name}.");
    }

    private sealed class CustomStrategy : ISubjectNameStrategy
    {
        public string GetSubjectName(string topic, string? recordType, bool isKey)
        {
            return $"custom/{topic}/{recordType}/{(isKey ? "key" : "value")}";
        }
    }
}
