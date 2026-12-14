using System.Buffers;
using System.Buffers.Binary;
using System.Reflection;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.SchemaRegistry.ProtobufNet;
using Dekaf.Serialization;
using ProtoBuf;
using ProtoBuf.Meta;
using SerializationContext = Dekaf.Serialization.SerializationContext;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public class ProtobufNetSchemaRegistryTests
{
    private static SerializationContext KeyContext()
    {
        return new SerializationContext { Topic = "orders", Component = SerializationComponent.Key };
    }

    private static SerializationContext ValueContext()
    {
        return new SerializationContext { Topic = "orders", Component = SerializationComponent.Value };
    }

    private static byte[] Serialize<T>(SchemaRegistrySerializer<T> serializer, T value, SerializationContext? context = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(value, ref buffer, context ?? ValueContext());
        return buffer.WrittenSpan.ToArray();
    }

    private static T GetBuilderField<T>(object builder, string name)
    {
        return builder.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(builder) is T field
            ? field
            : throw new InvalidOperationException($"Expected {name} to contain a {typeof(T).Name}.");
    }

    [Test]
    public async Task ProducerBuilder_KeyAndValue_RegisterUnderSeparateSubjectStrategies()
    {
        using var registry = new MockSchemaRegistryClient();
        ProducerBuilder<PnTestMessage, PnOrder> builder = Kafka.CreateProducer<PnTestMessage, PnOrder>();

        ProducerBuilder<PnTestMessage, PnOrder> configured = builder.UseProtobufNetSchemaRegistryForKeyAndValue(
            registry,
            new ProtobufNetSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.RecordName },
            new ProtobufNetSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.TopicRecordName });

        await Assert.That(configured).IsSameReferenceAs(builder);
        await using SchemaRegistrySerializer<PnTestMessage> keySerializer =
            GetBuilderField<SchemaRegistrySerializer<PnTestMessage>>(builder, "_keySerializer");
        await using SchemaRegistrySerializer<PnOrder> valueSerializer =
            GetBuilderField<SchemaRegistrySerializer<PnOrder>>(builder, "_valueSerializer");
        byte[] key = Serialize(keySerializer, new PnTestMessage { Id = 7 }, KeyContext());
        byte[] value = Serialize(valueSerializer, new PnOrder { Id = 42 });

        RegisteredSchema keySchema = await registry.GetSchemaBySubjectAsync("Dekaf.Tests.Unit.SchemaRegistry.PnTestMessage");
        RegisteredSchema valueSchema = await registry.GetSchemaBySubjectAsync("orders-Dekaf.Tests.Unit.SchemaRegistry.PnOrder");
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(key.AsSpan(1))).IsEqualTo(keySchema.Id);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(value.AsSpan(1))).IsEqualTo(valueSchema.Id);
    }

    [Test]
    public async Task ConsumerBuilder_KeyAndValue_RoundTripWithSeparateTypeModels()
    {
        using var registry = new MockSchemaRegistryClient();
        // Both contracts normally use field 1 for Id. Only the matching model reads the new tag.
        var keyModel = RuntimeTypeModel.Create();
        keyModel.Add(typeof(PnTestMessage), false).Add(7, nameof(PnTestMessage.Id));
        var valueModel = RuntimeTypeModel.Create();
        valueModel.Add(typeof(PnOrder), false).Add(8, nameof(PnOrder.Id));
        await using SchemaRegistrySerializer<PnTestMessage> keySerializer = ProtobufNetSchemaRegistry.CreateSerializer<PnTestMessage>(
            registry, new ProtobufNetSerializerConfig { TypeModel = keyModel });
        await using SchemaRegistrySerializer<PnOrder> valueSerializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(
            registry, new ProtobufNetSerializerConfig { TypeModel = valueModel });
        byte[] key = Serialize(keySerializer, new PnTestMessage { Id = 7 }, KeyContext());
        byte[] value = Serialize(valueSerializer, new PnOrder { Id = 42 });
        ConsumerBuilder<PnTestMessage, PnOrder> builder = Kafka.CreateConsumer<PnTestMessage, PnOrder>();

        ConsumerBuilder<PnTestMessage, PnOrder> configured = builder.UseProtobufNetSchemaRegistryForKeyAndValue(
            registry,
            new ProtobufNetDeserializerConfig { TypeModel = keyModel },
            new ProtobufNetDeserializerConfig { TypeModel = valueModel });

        await Assert.That(configured).IsSameReferenceAs(builder);
        await using SchemaRegistryDeserializer<PnTestMessage> keyDeserializer =
            GetBuilderField<SchemaRegistryDeserializer<PnTestMessage>>(builder, "_keyDeserializer");
        await using SchemaRegistryDeserializer<PnOrder> valueDeserializer =
            GetBuilderField<SchemaRegistryDeserializer<PnOrder>>(builder, "_valueDeserializer");
        await Assert.That(keyDeserializer.Deserialize(key, KeyContext()).Id).IsEqualTo(7);
        await Assert.That(valueDeserializer.Deserialize(value, ValueContext()).Id).IsEqualTo(42);
    }

    [Test]
    public async Task Serializer_RegistersProtobufNetGeneratedSchemaUnderTopicSubject()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnOrder> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(registry);

        _ = Serialize(serializer, new PnOrder { Id = 1 });

        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("orders-value");
        string expected = RuntimeTypeModel.Default.GetSchema(new SchemaGenerationOptions
        {
            Types = { typeof(PnOrder) },
            Syntax = ProtoSyntax.Proto3
        });
        await Assert.That(registered.Schema.SchemaType).IsEqualTo(SchemaType.Protobuf);
        await Assert.That(registered.Schema.SchemaString).IsEqualTo(expected);
    }

    [Test]
    public async Task Serializer_WritesConfluentFramingWithMessageIndexOfContract()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnOrder> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(registry);
        var order = new PnOrder { Id = 7, Name = "seven", Lines = { new PnLine { Sku = "a", Quantity = 2 } } };

        byte[] bytes = Serialize(serializer, order);

        int schemaId = (await registry.GetSchemaBySubjectAsync("orders-value")).Id;
        var expectedPayload = new ArrayBufferWriter<byte>();
        RuntimeTypeModel.Default.Serialize(expectedPayload, order);

        // PnLine sorts before PnOrder in the generated file, so the contract is message 1:
        // array length 1 and index 1, both zig-zag encoded.
        await Assert.That(bytes[0]).IsEqualTo((byte)0);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(1, 4))).IsEqualTo(schemaId);
        await Assert.That(bytes.AsSpan(5, 2).ToArray()).IsEquivalentTo(new byte[] { 2, 2 });
        await Assert.That(bytes.AsSpan(7).ToArray()).IsEquivalentTo(expectedPayload.WrittenSpan.ToArray());
    }

    [Test]
    public async Task Serializer_FirstMessageUsesSingleZeroIndexByte()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnTestMessage> serializer =
            ProtobufNetSchemaRegistry.CreateSerializer<PnTestMessage>(registry);

        byte[] bytes = Serialize(serializer, new PnTestMessage { Id = 3 });

        await Assert.That(bytes[5]).IsEqualTo((byte)0);
        await Assert.That(bytes.AsSpan(6).ToArray()).IsEquivalentTo(new byte[] { 0x08, 0x03 });
    }

    [Test]
    public async Task Serializer_IndexesRootMessageOfProtoIncludeHierarchy()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnCircle> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnCircle>(
            registry,
            new ProtobufNetSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.RecordName });
        await using SchemaRegistryDeserializer<PnCircle> deserializer =
            ProtobufNetSchemaRegistry.CreateDeserializer<PnCircle>(registry);

        byte[] bytes = Serialize(serializer, new PnCircle { Name = "c", Radius = 2 });
        PnCircle result = deserializer.Deserialize(bytes, ValueContext());

        // protobuf-net writes a subtype inside its root base message, and PnShape sorts after
        // PnCircle in the generated file, so the payload's message is index 1.
        await Assert.That(bytes.AsSpan(5, 2).ToArray()).IsEquivalentTo(new byte[] { 2, 2 });
        IReadOnlyList<string> subjects = await registry.GetAllSubjectsAsync();
        await Assert.That(string.Join(",", subjects)).IsEqualTo("Dekaf.Tests.Unit.SchemaRegistry.PnShape");
        await Assert.That(result.Name).IsEqualTo("c");
        await Assert.That(result.Radius).IsEqualTo(2);
    }

    [Test]
    public async Task RoundTrip_ProtobufNetSerializerToProtobufNetDeserializer()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnOrder> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(registry);
        await using SchemaRegistryDeserializer<PnOrder> deserializer = ProtobufNetSchemaRegistry.CreateDeserializer<PnOrder>(registry);
        var order = new PnOrder
        {
            Id = 42,
            Name = "answer",
            Status = PnStatus.Open,
            Lines = { new PnLine { Sku = "x", Quantity = 1 }, new PnLine { Sku = "y", Quantity = 5 } }
        };

        PnOrder result = deserializer.Deserialize(Serialize(serializer, order), ValueContext());

        await Assert.That(result.Id).IsEqualTo(42);
        await Assert.That(result.Name).IsEqualTo("answer");
        await Assert.That(result.Status).IsEqualTo(PnStatus.Open);
        await Assert.That(result.Lines.Count).IsEqualTo(2);
        await Assert.That(result.Lines[1].Sku).IsEqualTo("y");
        await Assert.That(result.Lines[1].Quantity).IsEqualTo(5);
    }

    [Test]
    public async Task ProtobufNetSerializer_IsReadableByGoogleProtobufDeserializer()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnTestMessage> serializer =
            ProtobufNetSchemaRegistry.CreateSerializer<PnTestMessage>(registry);
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry);

        byte[] bytes = Serialize(serializer, new PnTestMessage { Id = 11, Name = "interop", Value = 2.5 });
        TestMessage result = deserializer.Deserialize(bytes, ValueContext());

        await Assert.That(result.Id).IsEqualTo(11);
        await Assert.That(result.Name).IsEqualTo("interop");
        await Assert.That(result.Value).IsEqualTo(2.5);
    }

    [Test]
    public async Task GoogleProtobufSerializer_IsReadableByProtobufNetDeserializer()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry);
        await using SchemaRegistryDeserializer<PnTestMessage> deserializer =
            ProtobufNetSchemaRegistry.CreateDeserializer<PnTestMessage>(registry);

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(new TestMessage { Id = 12, Name = "google", Value = 4.25 }, ref buffer, ValueContext());
        PnTestMessage result = deserializer.Deserialize(buffer.WrittenMemory, ValueContext());

        await Assert.That(result.Id).IsEqualTo(12);
        await Assert.That(result.Name).IsEqualTo("google");
        await Assert.That(result.Value).IsEqualTo(4.25);
    }

    [Test]
    [Arguments(SubjectNameStrategy.RecordName, false, "Dekaf.Tests.Unit.SchemaRegistry.PnOrder")]
    [Arguments(SubjectNameStrategy.TopicRecordName, false, "orders-Dekaf.Tests.Unit.SchemaRegistry.PnOrder")]
    [Arguments(SubjectNameStrategy.RecordName, true, "Dekaf.Tests.Unit.SchemaRegistry.PnOrder-value")]
    [Arguments(SubjectNameStrategy.TopicRecordName, true, "orders-Dekaf.Tests.Unit.SchemaRegistry.PnOrder-value")]
    public async Task RecordStrategies_UseFullyQualifiedProtobufMessageName(
        SubjectNameStrategy strategy,
        bool legacy,
        string expectedSubject)
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnOrder> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(
            registry,
            new ProtobufNetSerializerConfig { SubjectNameStrategy = strategy, UseLegacySubjectNames = legacy });

        _ = Serialize(serializer, new PnOrder { Id = 1 });

        IReadOnlyList<string> subjects = await registry.GetAllSubjectsAsync();
        await Assert.That(string.Join(",", subjects)).IsEqualTo(expectedSubject);
    }

    [Test]
    public async Task RecordStrategy_UsesProtoContractNameOverClrName()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnRenamed> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnRenamed>(
            registry,
            new ProtobufNetSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.RecordName });

        _ = Serialize(serializer, new PnRenamed { A = 1 });

        IReadOnlyList<string> subjects = await registry.GetAllSubjectsAsync();
        await Assert.That(string.Join(",", subjects)).IsEqualTo("Dekaf.Tests.Unit.SchemaRegistry.renamed_message");
    }

    [Test]
    public async Task CustomSubjectNameStrategy_ReceivesProtobufMessageName()
    {
        using var registry = new MockSchemaRegistryClient();
        var strategy = new CapturingSubjectNameStrategy();
        await using SchemaRegistrySerializer<PnOrder> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(
            registry,
            new ProtobufNetSerializerConfig { CustomSubjectNameStrategy = strategy });

        _ = Serialize(serializer, new PnOrder { Id = 1 });

        await Assert.That(strategy.RecordType).IsEqualTo("Dekaf.Tests.Unit.SchemaRegistry.PnOrder");
        IReadOnlyList<string> subjects = await registry.GetAllSubjectsAsync();
        await Assert.That(string.Join(",", subjects)).IsEqualTo("custom-Dekaf.Tests.Unit.SchemaRegistry.PnOrder");
    }

    [Test]
    public async Task AsyncSubjectNameStrategy_ReceivesProtobufMessageName()
    {
        using var registry = new MockSchemaRegistryClient();
        var strategy = new CapturingSubjectNameStrategy();
        await using SchemaRegistrySerializer<PnOrder> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(
            registry,
            new ProtobufNetSerializerConfig { AsyncSubjectNameStrategy = strategy });

        await serializer.PrepareAsync(new PnOrder(), ValueContext());
        _ = Serialize(serializer, new PnOrder { Id = 1 });

        await Assert.That(strategy.RecordType).IsEqualTo("Dekaf.Tests.Unit.SchemaRegistry.PnOrder");
        IReadOnlyList<string> subjects = await registry.GetAllSubjectsAsync();
        await Assert.That(string.Join(",", subjects)).IsEqualTo("custom-Dekaf.Tests.Unit.SchemaRegistry.PnOrder");
    }

    [Test]
    public async Task AssociatedNameStrategy_CacheInvalidationRefreshesPreparedSubject()
    {
        using var registry = new MockSchemaRegistryClient();
        await SetAssociationAsync(registry, "orders", "orders-v1");
        var strategy = new AssociatedNameStrategy(registry);
        await using SchemaRegistrySerializer<PnOrder> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(
            registry,
            new ProtobufNetSerializerConfig { AsyncSubjectNameStrategy = strategy });

        ResolvedSchemaContext first = await serializer.PrepareAsync("orders", new PnOrder());
        await registry.DeleteAssociationsAsync("orders", "topic", ["value"]);
        await SetAssociationAsync(registry, "orders", "orders-v2");
        strategy.ClearCache();
        ResolvedSchemaContext second = await serializer.PrepareAsync("orders", new PnOrder());

        await Assert.That(first.Subject).IsEqualTo("orders-v1");
        await Assert.That(second.Subject).IsEqualTo("orders-v2");
    }

    [Test]
    public async Task CreateSerializer_RejectsSchemaThatImportsProtobufNetBclTypes()
    {
        using var registry = new MockSchemaRegistryClient();

        NotSupportedException? exception = await Assert.That(
                () => ProtobufNetSchemaRegistry.CreateSerializer<PnBclTimestamp>(registry))
            .Throws<NotSupportedException>();

        await Assert.That(exception!.Message).Contains("protobuf-net/bcl.proto");
    }

    [Test]
    public async Task CreateSerializer_AllowsWellKnownTypeImports()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnWellKnownTimestamp> serializer =
            ProtobufNetSchemaRegistry.CreateSerializer<PnWellKnownTimestamp>(registry);
        await using SchemaRegistryDeserializer<PnWellKnownTimestamp> deserializer =
            ProtobufNetSchemaRegistry.CreateDeserializer<PnWellKnownTimestamp>(registry);
        var when = new DateTime(2026, 12, 10, 8, 30, 0, DateTimeKind.Utc);

        PnWellKnownTimestamp result = deserializer.Deserialize(
            Serialize(serializer, new PnWellKnownTimestamp { When = when }),
            ValueContext());

        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("orders-value");
        await Assert.That(registered.Schema.SchemaString).Contains("import \"google/protobuf/timestamp.proto\";");
        await Assert.That(result.When).IsEqualTo(when);
    }

    [Test]
    public async Task Deserializer_SkipsMultiElementMessageIndexArray()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "orders-value",
            new Schema { SchemaType = SchemaType.Protobuf, SchemaString = "syntax = \"proto3\";" });
        await using SchemaRegistryDeserializer<PnTestMessage> deserializer =
            ProtobufNetSchemaRegistry.CreateDeserializer<PnTestMessage>(registry);

        // Index path [1, 0]: length 2, then 1 and 0, all zig-zag encoded.
        byte[] bytes = Frame(schemaId, [4, 2, 0, 0x08, 0x09]);
        PnTestMessage result = deserializer.Deserialize(bytes, ValueContext());

        await Assert.That(result.Id).IsEqualTo(9);
    }

    [Test]
    public async Task Deserializer_RejectsTruncatedMessageIndexArray()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "orders-value",
            new Schema { SchemaType = SchemaType.Protobuf, SchemaString = "syntax = \"proto3\";" });
        await using SchemaRegistryDeserializer<PnTestMessage> deserializer =
            ProtobufNetSchemaRegistry.CreateDeserializer<PnTestMessage>(registry);

        await Assert.That(() => deserializer.Deserialize(Frame(schemaId, [6, 2]), ValueContext()))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task Deserializer_RejectsOverflowingMessageIndexArrayLength()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "orders-value",
            new Schema { SchemaType = SchemaType.Protobuf, SchemaString = "syntax = \"proto3\";" });
        await using SchemaRegistryDeserializer<PnTestMessage> deserializer =
            ProtobufNetSchemaRegistry.CreateDeserializer<PnTestMessage>(registry);

        // A five-byte varint whose last byte carries bits beyond 32: truncating it would read as the [0] shorthand.
        byte[] bytes = Frame(schemaId, [0x80, 0x80, 0x80, 0x80, 0x10, 0x08, 0x09]);

        await Assert.That(() => deserializer.Deserialize(bytes, ValueContext()))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task Deserializer_RejectsNonProtobufSchema()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "orders-value",
            new Schema { SchemaType = SchemaType.Json, SchemaString = "{}" });
        await using SchemaRegistryDeserializer<PnTestMessage> deserializer =
            ProtobufNetSchemaRegistry.CreateDeserializer<PnTestMessage>(registry);

        await Assert.That(() => deserializer.Deserialize(Frame(schemaId, [0, 0x08, 0x01]), ValueContext()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(0, new byte[] { 0 })]
    [Arguments(1, new byte[] { 2, 2 })]
    [Arguments(64, new byte[] { 2, 0x80, 0x01 })]
    public async Task EncodeMessageIndexes_MatchesConfluentEncoding(int index, byte[] expected)
    {
        byte[] encoded = ProtobufNetContract.EncodeMessageIndexes(index);

        await Assert.That(encoded).IsEquivalentTo(expected);
        await Assert.That(ProtobufNetContract.ReadMessageIndexesLength(encoded)).IsEqualTo(expected.Length);
    }

    [Test]
    public async Task Serialize_SteadyStateAllocatesNothingPerMessage()
    {
        using var registry = new MockSchemaRegistryClient();
        await using SchemaRegistrySerializer<PnOrder> serializer = ProtobufNetSchemaRegistry.CreateSerializer<PnOrder>(registry);
        var order = new PnOrder { Id = 7, Name = "seven", Lines = { new PnLine { Sku = "a", Quantity = 2 } } };
        var buffer = new ArrayBufferWriter<byte>(256);
        SerializationContext context = ValueContext();
        for (int i = 0; i < 100; i++)
        {
            buffer.ResetWrittenCount();
            serializer.Serialize(order, ref buffer, context);
        }

        // One-off runtime allocations can land on this thread inside a window; a per-message
        // allocation shows up in every round, so keep the smallest of several rounds.
        long minAllocated = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1_000; i++)
            {
                buffer.ResetWrittenCount();
                serializer.Serialize(order, ref buffer, context);
            }

            minAllocated = Math.Min(minAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        await Assert.That(minAllocated).IsEqualTo(0);
    }

    private static Task<AssociationResponse> SetAssociationAsync(
        ISchemaRegistryClient registry,
        string topic,
        string subject)
    {
        return registry.CreateAssociationAsync(new AssociationCreateOrUpdateRequest
        {
            ResourceName = topic,
            ResourceNamespace = AssociatedNameStrategy.NamespaceWildcard,
            ResourceId = topic,
            ResourceType = "topic",
            Associations =
            [
                new AssociationCreateOrUpdateInfo
                {
                    Subject = subject,
                    AssociationType = "value",
                    Lifecycle = "WEAK"
                }
            ]
        });
    }

    private static byte[] Frame(int schemaId, byte[] payload)
    {
        byte[] bytes = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(1, 4), schemaId);
        payload.CopyTo(bytes.AsSpan(5));
        return bytes;
    }

    private sealed class CapturingSubjectNameStrategy : ISubjectNameStrategy, IAsyncSubjectNameStrategy
    {
        public string? RecordType
        {
            get; private set;
        }

        public string GetSubjectName(string topic, string? recordType, bool isKey)
        {
            RecordType = recordType;
            return "custom-" + recordType;
        }

        public ValueTask<string> GetSubjectNameAsync(
            string topic,
            string? recordType,
            bool isKey,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(GetSubjectName(topic, recordType, isKey));
        }
    }
}

[ProtoContract]
public sealed class PnOrder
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
    public List<PnLine> Lines
    {
        get;
    } = [];

    [ProtoMember(4)]
    public PnStatus Status
    {
        get; set;
    }
}

[ProtoContract]
public sealed class PnLine
{
    [ProtoMember(1)]
    public string? Sku
    {
        get; set;
    }

    [ProtoMember(2)]
    public int Quantity
    {
        get; set;
    }
}

public enum PnStatus
{
    None = 0,
    Open = 1
}

/// <summary>
/// protobuf-net equivalent of <see cref="TestMessage" />.
/// </summary>
[ProtoContract]
public sealed class PnTestMessage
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
    public double Value
    {
        get; set;
    }
}

[ProtoContract]
[ProtoInclude(10, typeof(PnCircle))]
public class PnShape
{
    [ProtoMember(1)]
    public string? Name
    {
        get; set;
    }
}

[ProtoContract]
public sealed class PnCircle : PnShape
{
    [ProtoMember(1)]
    public int Radius
    {
        get; set;
    }
}

[ProtoContract(Name = "renamed_message")]
public sealed class PnRenamed
{
    [ProtoMember(1)]
    public int A
    {
        get; set;
    }
}

[ProtoContract]
public sealed class PnBclTimestamp
{
    [ProtoMember(1)]
    public DateTime When
    {
        get; set;
    }
}

[ProtoContract]
[CompatibilityLevel(CompatibilityLevel.Level300)]
public sealed class PnWellKnownTimestamp
{
    [ProtoMember(1)]
    public DateTime When
    {
        get; set;
    }
}
