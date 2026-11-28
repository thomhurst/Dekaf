using System.Buffers.Binary;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using Google.Protobuf;
using NSubstitute;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public class ProtobufSchemaRegistryDeserializerTests
{
    private static SerializationContext CreateContext(string topic = "test-topic", bool isKey = false)
    {
        return new()
        {
            Topic = topic,
            Component = isKey ? SerializationComponent.Key : SerializationComponent.Value
        };
    }

    private sealed class CapturingRuleExecutor(byte[]? deserializedPayload = null) : ISchemaRegistryRuleExecutor
    {
        public SchemaRegistryRuleContext? Context
        {
            get; private set;
        }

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
            Context = SchemaRegistryRuleContextSnapshot.Capture(context);
            return deserializedPayload ?? payload;
        }
    }

    private sealed class CapturingRuleHandler : ISchemaRegistryRuleHandler
    {
        public string Type => "CAPTURE";
        public bool WasCalled
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            return payload;
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            WasCalled = true;
            return payload;
        }
    }

    private static byte[] CreateWireBytes(int schemaId, TestMessage message)
    {
        byte[] protoBytes = message.ToByteArray();
        byte[] wireBytes = new byte[1 + 4 + 1 + protoBytes.Length];
        wireBytes[0] = 0x00;
        BinaryPrimitives.WriteInt32BigEndian(wireBytes.AsSpan(1, 4), schemaId);
        wireBytes[5] = 0;
        protoBytes.CopyTo(wireBytes.AsSpan(6));
        return wireBytes;
    }

    [Test]
    public async Task Deserialize_ReadsCorrectWireFormat()
    {
        // Arrange
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        schemaRegistry.GetSchemaAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Schema
            {
                SchemaType = SchemaType.Protobuf,
                SchemaString = "syntax = \"proto3\";"
            }));

        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry);

        // Create a message to serialize
        var originalMessage = new TestMessage { Id = 42, Name = "Hello", Value = 3.14 };

        // Build the wire format manually
        byte[] protoBytes = originalMessage.ToByteArray();
        byte[] wireBytes = new byte[1 + 4 + 1 + protoBytes.Length]; // magic + schemaId + indexes + proto

        wireBytes[0] = 0x00; // Magic byte
        BinaryPrimitives.WriteInt32BigEndian(wireBytes.AsSpan(1, 4), 123); // Schema ID
        wireBytes[5] = 0; // Single top-level message index [0]
        protoBytes.CopyTo(wireBytes.AsSpan(6));

        // Act
        TestMessage result = deserializer.Deserialize(wireBytes, CreateContext());

        // Assert
        await Assert.That(result.Id).IsEqualTo(42);
        await Assert.That(result.Name).IsEqualTo("Hello");
        await Assert.That(result.Value).IsEqualTo(3.14);
    }

    [Test]
    public async Task Deserialize_UsesCachedSchema_WhenValidationEnabled()
    {
        // Arrange
        var schemaRegistry = new MockSchemaRegistryClient();
        int schemaId = await schemaRegistry.RegisterSchemaAsync("test-topic-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "syntax = \"proto3\";"
        });

        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry);

        var originalMessage = new TestMessage { Id = 42, Name = "Hello", Value = 3.14 };
        byte[] protoBytes = originalMessage.ToByteArray();
        byte[] wireBytes = new byte[1 + 4 + 1 + protoBytes.Length];

        wireBytes[0] = 0x00;
        BinaryPrimitives.WriteInt32BigEndian(wireBytes.AsSpan(1, 4), schemaId);
        wireBytes[5] = 0;
        protoBytes.CopyTo(wireBytes.AsSpan(6));

        // Act
        TestMessage result = deserializer.Deserialize(wireBytes, CreateContext());

        // Assert
        await Assert.That(result.Id).IsEqualTo(42);
        await Assert.That(schemaRegistry.TryGetCachedSchemaCallCount).IsEqualTo(1);
        await Assert.That(schemaRegistry.GetSchemaCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task Deserialize_RuleExecutor_TransformsMessageBytes_AfterMessageIndexes()
    {
        var schemaRegistry = new MockSchemaRegistryClient();
        var schema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "syntax = \"proto3\";"
        };
        int schemaId = await schemaRegistry.RegisterSchemaAsync(TestMessage.Descriptor.FullName, schema);
        var replacement = new TestMessage { Id = 9, Name = "Plain", Value = 1.25 };
        var executor = new CapturingRuleExecutor(replacement.ToByteArray());
        var config = new ProtobufDeserializerConfig
        {
            SubjectNameStrategy = SubjectNameStrategy.RecordName,
            RuleExecutor = executor
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry, config);
        byte[] wireBytes = CreateWireBytes(schemaId, new TestMessage { Id = 1, Name = "Encrypted", Value = 3.14 });

        TestMessage result = deserializer.Deserialize(wireBytes, CreateContext(isKey: true));

        await Assert.That(result.Id).IsEqualTo(replacement.Id);
        await Assert.That(result.Name).IsEqualTo(replacement.Name);
        await Assert.That(result.Value).IsEqualTo(replacement.Value);
        await Assert.That(executor.Context).IsNotNull();
        await Assert.That(executor.Context!.PayloadFormat).IsEqualTo(SchemaRegistryPayloadFormat.Protobuf);
        await Assert.That(executor.Context.Subject).IsEqualTo(TestMessage.Descriptor.FullName);
        await Assert.That(executor.Context.SchemaId).IsEqualTo(schemaId);
        await Assert.That(executor.Context.Schema).IsSameReferenceAs(schema);
    }

    [Test]
    public async Task Deserialize_ThrowsOnInvalidMagicByte()
    {
        // Arrange
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry);

        byte[] invalidBytes = new byte[] { 0x01, 0, 0, 0, 123, 1, 0 }; // Invalid magic byte

        // Act & Assert
        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.FromResult(deserializer.Deserialize(invalidBytes, CreateContext())));

        await Assert.That(exception!.Message).Contains("Unknown magic byte");
    }

    [Test]
    public async Task Deserialize_ThrowsOnTooShortMessage()
    {
        // Arrange
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry);

        byte[] shortBytes = new byte[] { 0x00, 0, 0 }; // Only 3 bytes

        // Act & Assert
        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.FromResult(deserializer.Deserialize(shortBytes, CreateContext())));

        await Assert.That(exception!.Message).Contains("too short");
    }

    [Test]
    public async Task Deserialize_ValidatesSchemaType()
    {
        // Arrange
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        schemaRegistry.GetSchemaAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Schema
            {
                SchemaType = SchemaType.Json, // Wrong type!
                SchemaString = "{}"
            }));

        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry);

        byte[] wireBytes = new byte[] { 0x00, 0, 0, 0, 42, 1, 0, 8, 1 }; // Valid format with minimal proto

        // Act & Assert
        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.FromResult(deserializer.Deserialize(wireBytes, CreateContext())));

        await Assert.That(exception!.Message).Contains("not a Protobuf schema");
    }

    [Test]
    public async Task Deserialize_SkipsSchemaValidation()
    {
        // Arrange
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        var config = new ProtobufDeserializerConfig { SkipSchemaValidation = true };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry, config);

        // Create a valid wire format message
        var originalMessage = new TestMessage { Id = 42, Name = "Hello", Value = 3.14 };
        byte[] protoBytes = originalMessage.ToByteArray();
        byte[] wireBytes = new byte[1 + 4 + 1 + protoBytes.Length];

        wireBytes[0] = 0x00;
        BinaryPrimitives.WriteInt32BigEndian(wireBytes.AsSpan(1, 4), 123);
        wireBytes[5] = 0;
        protoBytes.CopyTo(wireBytes.AsSpan(6));

        // Act
        TestMessage result = deserializer.Deserialize(wireBytes, CreateContext());

        // Assert - schema registry should not be called
        await schemaRegistry.DidNotReceive().GetSchemaAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await Assert.That(result.Id).IsEqualTo(42);
    }

    [Test]
    public async Task Deserialize_RuleExecutor_SkipSchemaValidation_PassesNullSchema()
    {
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        var executor = new CapturingRuleExecutor();
        var config = new ProtobufDeserializerConfig
        {
            SkipSchemaValidation = true,
            RuleExecutor = executor
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry, config);
        byte[] wireBytes = CreateWireBytes(123, new TestMessage { Id = 42, Name = "Hello", Value = 3.14 });

        TestMessage result = deserializer.Deserialize(wireBytes, CreateContext());

        await schemaRegistry.DidNotReceive().GetSchemaAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await Assert.That(result.Id).IsEqualTo(42);
        await Assert.That(executor.Context).IsNotNull();
        await Assert.That(executor.Context!.SchemaId).IsEqualTo(123);
        await Assert.That(executor.Context.Subject).IsEqualTo("test-topic-value");
        await Assert.That(executor.Context.Schema).IsNull();
    }

    [Test]
    public async Task Deserialize_BuiltInRuleExecutor_SkipSchemaValidation_LoadsRuleMetadata()
    {
        var schema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "syntax = \"proto3\";",
            RuleSet = new SchemaRuleSet
            {
                DomainRules =
                [
                    new SchemaRule
                    {
                        Name = "capture",
                        Kind = SchemaRuleKind.Transform,
                        Mode = SchemaRuleMode.Read,
                        Type = "CAPTURE"
                    }
                ]
            }
        };
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        schemaRegistry.GetSchemaAsync(123, "test-topic-value", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(schema));
        var handler = new CapturingRuleHandler();
        var config = new ProtobufDeserializerConfig
        {
            SkipSchemaValidation = true,
            RuleExecutor = new SchemaRegistryRuleExecutor([handler])
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(
            schemaRegistry,
            config);
        byte[] wireBytes = CreateWireBytes(123, new TestMessage { Id = 42 });

        TestMessage result = deserializer.Deserialize(wireBytes, CreateContext());

        await schemaRegistry.Received(1).GetSchemaAsync(
            123,
            "test-topic-value",
            Arg.Any<CancellationToken>());
        await Assert.That(handler.WasCalled).IsTrue();
        await Assert.That(result.Id).IsEqualTo(42);
    }

    [Test]
    public async Task Deserialize_InlineValidation_SkipSchemaValidation_LoadsRegisteredDescriptor()
    {
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        schemaRegistry.GetSchemaAsync(123, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Schema
            {
                SchemaType = SchemaType.Protobuf,
                SchemaString = TestMessage.Descriptor.File.SerializedData.ToBase64()
            }));
        var config = new ProtobufDeserializerConfig
        {
            SkipSchemaValidation = true,
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(
            schemaRegistry,
            config);
        byte[] wireBytes = CreateWireBytes(123, new TestMessage { Id = 42 });

        TestMessage result = deserializer.Deserialize(wireBytes, CreateContext());

        await schemaRegistry.Received(1).GetSchemaAsync(123, Arg.Any<CancellationToken>());
        await Assert.That(result.Id).IsEqualTo(42);
    }

    [Test]
    public async Task Deserialize_SkipsConfluentZigZagEncodedMessageIndexes()
    {
        // Arrange
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        schemaRegistry.GetSchemaAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new Schema
            {
                SchemaType = SchemaType.Protobuf,
                SchemaString = "syntax = \"proto3\";"
            }));

        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry);
        var originalMessage = new TestMessage { Id = 42, Name = "Nested", Value = 6.28 };
        byte[] protoBytes = originalMessage.ToByteArray();
        byte[] wireBytes = new byte[1 + 4 + 3 + protoBytes.Length];

        wireBytes[0] = 0x00;
        BinaryPrimitives.WriteInt32BigEndian(wireBytes.AsSpan(1, 4), 123);
        wireBytes[5] = 4; // zigzag length: 2
        wireBytes[6] = 2; // zigzag index: 1
        wireBytes[7] = 0; // zigzag index: 0
        protoBytes.CopyTo(wireBytes.AsSpan(8));

        // Act
        TestMessage result = deserializer.Deserialize(wireBytes, CreateContext());

        // Assert
        await Assert.That(result.Id).IsEqualTo(42);
        await Assert.That(result.Name).IsEqualTo("Nested");
        await Assert.That(result.Value).IsEqualTo(6.28);
    }

    [Test]
    public async Task DisposeAsync_DisposesOwnedClient()
    {
        // Arrange
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry, ownsClient: true);

        // Act
        await deserializer.DisposeAsync();

        // Assert
        schemaRegistry.Received(1).Dispose();
    }

    [Test]
    public async Task DisposeAsync_DoesNotDisposeNonOwnedClient()
    {
        // Arrange
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(schemaRegistry, ownsClient: false);

        // Act
        await deserializer.DisposeAsync();

        // Assert
        schemaRegistry.DidNotReceive().Dispose();
    }
}
