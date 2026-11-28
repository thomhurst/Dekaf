using System.Buffers;
using System.Buffers.Binary;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.SchemaRegistry.ProtobufFixtures;
using Google.Protobuf;
using NSubstitute;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public class ProtobufSchemaIdentityTests
{
    [Test]
    public async Task Serialize_Header_WritesGuidAndMessageIndexesOutsidePayload()
    {
        var registry = new MockSchemaRegistryClient();
        Schema schema = CreateSchema();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", schema);
        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("identity-value");
        SerializationContext context = CreateContext(headers: new Headers());
        var config = new ProtobufSerializerConfig
        {
            AutoRegisterSchemas = false,
            SchemaIdStrategy = SchemaIdSerializerStrategy.Header
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry, config);
        var message = new TestMessage { Id = 42, Name = "header", Value = 1.25 };
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(message, ref destination, context);

        await Assert.That(destination.WrittenSpan.ToArray()).IsEquivalentTo(message.ToByteArray());
        Header? header = context.Headers!.GetFirst(SchemaIdentityHeaderNames.Value);
        await Assert.That(header).IsNotNull();
        ReadOnlyMemory<byte> headerValue = header!.Value.Value;
        await Assert.That(headerValue.Length).IsEqualTo(18);
        await Assert.That(headerValue.Span[0]).IsEqualTo((byte)1);
        await Assert.That(new Guid(headerValue.Span[1..17], bigEndian: true))
            .IsEqualTo(Guid.Parse(registered.Guid!));
        await Assert.That(headerValue.Span[17]).IsEqualTo((byte)0);
        await Assert.That(schemaId).IsEqualTo(registered.Id);
    }

    [Test]
    public async Task Serialize_ExplicitId_WinsOverLatestAndRegistration()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", CreateSchema());
        var config = new ProtobufSerializerConfig
        {
            UseSchemaId = schemaId,
            UseLatestVersion = true,
            AutoRegisterSchemas = true
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry, config);
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new TestMessage { Id = 7 }, ref destination, CreateContext());

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5]))
            .IsEqualTo(schemaId);
        await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serialize_ExplicitId_AcceptsRegistrySerializedDescriptorWithDefaultFileName()
    {
        var registry = new MockSchemaRegistryClient();
        Google.Protobuf.Reflection.FileDescriptorProto registryDescriptor = TestMessage.Descriptor.File.ToProto();
        registryDescriptor.Name = "default";
        int schemaId = await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = registryDescriptor.ToByteString().ToBase64()
        });
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            registry,
            new ProtobufSerializerConfig { UseSchemaId = schemaId });
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new TestMessage { Id = 7 }, ref destination, CreateContext());

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5]))
            .IsEqualTo(schemaId);
    }

    [Test]
    public async Task Serialize_ExplicitId_RejectsDescriptorWithDifferentNonCanonicalFileName()
    {
        var registry = new MockSchemaRegistryClient();
        Google.Protobuf.Reflection.FileDescriptorProto registryDescriptor = TestMessage.Descriptor.File.ToProto();
        registryDescriptor.Name = "different.proto";
        int schemaId = await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = registryDescriptor.ToByteString().ToBase64()
        });
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            registry,
            new ProtobufSerializerConfig { UseSchemaId = schemaId });
        var destination = new ArrayBufferWriter<byte>();

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            serializer.Serialize(new TestMessage(), ref destination, CreateContext());
            return Task.CompletedTask;
        });

        await Assert.That(exception!.Message).Contains("does not match Protobuf message type");
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serialize_ExplicitId_RejectsNonProtobufSchema()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}"
        });
        var config = new ProtobufSerializerConfig { UseSchemaId = schemaId };
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry, config);
        var destination = new ArrayBufferWriter<byte>();

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            serializer.Serialize(new TestMessage(), ref destination, CreateContext());
            return Task.CompletedTask;
        });

        await Assert.That(exception!.Message).Contains("expected Protobuf");
    }

    [Test]
    public async Task Serialize_ExplicitId_RejectsDifferentProtobufDescriptor()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = Google.Protobuf.WellKnownTypes.StringValue.Descriptor.File.SerializedData.ToBase64()
        });
        var config = new ProtobufSerializerConfig { UseSchemaId = schemaId };
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry, config);
        var destination = new ArrayBufferWriter<byte>();

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            serializer.Serialize(new TestMessage(), ref destination, CreateContext());
            return Task.CompletedTask;
        });

        await Assert.That(exception!.Message).Contains("does not match Protobuf message type");
        await Assert.That(exception.Message).Contains(TestMessage.Descriptor.FullName);
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serialize_ExplicitId_AcceptsMatchingProtobufReferenceGraph()
    {
        var registry = new MockSchemaRegistryClient();
        RegisteredSchema registered = await RegisterReferenceGraphAsync(registry);
        int schemaId = await registry.RegisterSchemaAsync("identity-value", registered.Schema);
        var config = new ProtobufSerializerConfig { UseSchemaId = schemaId };
        await using var serializer = new ProtobufSchemaRegistrySerializer<ReferenceGraphMessage>(registry, config);
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new ReferenceGraphMessage(), ref destination, CreateContext());

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5]))
            .IsEqualTo(schemaId);
    }

    [Test]
    public async Task Serialize_ExplicitId_NonConcreteClientRequestsSerializedReferenceGraph()
    {
        var backingRegistry = new MockSchemaRegistryClient();
        RegisteredSchema registered = await RegisterReferenceGraphAsync(backingRegistry);
        IFormattedSchemaRegistryClient registry = Substitute.For<IFormattedSchemaRegistryClient>();
        registry.GetSchemaWithFormatAsync(
                registered.Id,
                "identity-value",
                "serialized",
                Arg.Any<CancellationToken>())
            .Returns(registered.Schema);
        registry.GetSchemaBySubjectWithFormatAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                true,
                "serialized",
                Arg.Any<CancellationToken>())
            .Returns(call => backingRegistry.GetSchemaBySubjectAsync(
                call.ArgAt<string>(0),
                call.ArgAt<string>(1),
                call.ArgAt<CancellationToken>(4)));
        await using var serializer = new ProtobufSchemaRegistrySerializer<ReferenceGraphMessage>(
            registry,
            new ProtobufSerializerConfig { UseSchemaId = registered.Id });
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new ReferenceGraphMessage(), ref destination, CreateContext());

        await registry.Received(1).GetSchemaWithFormatAsync(
            registered.Id,
            "identity-value",
            "serialized",
            Arg.Any<CancellationToken>());
        await registry.Received().GetSchemaBySubjectWithFormatAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            true,
            "serialized",
            Arg.Any<CancellationToken>());
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5]))
            .IsEqualTo(registered.Id);
    }

    [Test]
    public async Task Serialize_ExplicitId_WithoutSchemaReferences_AcceptsMatchingRootDescriptor()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = ReferenceGraphMessage.Descriptor.File.SerializedData.ToBase64()
        });
        var config = new ProtobufSerializerConfig
        {
            UseSchemaId = schemaId,
            UseSchemaReferences = false
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<ReferenceGraphMessage>(registry, config);
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new ReferenceGraphMessage(), ref destination, CreateContext());

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5]))
            .IsEqualTo(schemaId);
    }

    [Test]
    public async Task Serialize_ExplicitId_AcceptsKnownTypeReferencesFromDifferentSkipSetting()
    {
        var registry = new MockSchemaRegistryClient();
        Google.Protobuf.Reflection.FileDescriptor descriptor = Google.Protobuf.WellKnownTypes.Api.Descriptor.File;
        var references = new SchemaReference[descriptor.Dependencies.Count];
        for (int index = 0; index < descriptor.Dependencies.Count; index++)
        {
            Google.Protobuf.Reflection.FileDescriptor dependency = descriptor.Dependencies[index];
            _ = await registry.RegisterSchemaAsync(dependency.Name, new Schema
            {
                SchemaType = SchemaType.Protobuf,
                SchemaString = dependency.SerializedData.ToBase64()
            });
            references[index] = new SchemaReference
            {
                Name = dependency.Name,
                Subject = dependency.Name,
                Version = 1
            };
        }

        int schemaId = await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = descriptor.SerializedData.ToBase64(),
            References = references
        });
        var config = new ProtobufSerializerConfig { UseSchemaId = schemaId };
        await using var serializer = new ProtobufSchemaRegistrySerializer<Google.Protobuf.WellKnownTypes.Api>(
            registry,
            config);
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new Google.Protobuf.WellKnownTypes.Api(), ref destination, CreateContext());

        await Assert.That(descriptor.Dependencies.Count).IsGreaterThan(0);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5]))
            .IsEqualTo(schemaId);
    }

    [Test]
    public async Task Serialize_ExplicitId_RejectsDifferentNestedProtobufReferenceVersion()
    {
        var registry = new MockSchemaRegistryClient();
        RegisteredSchema registered = await RegisterReferenceGraphAsync(registry);
        RegisteredSchema registeredLeft = await registry.GetSchemaBySubjectAsync("deps/left.proto", "1");
        _ = await registry.RegisterSchemaAsync("shared/base.proto", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = Google.Protobuf.WellKnownTypes.StringValue.Descriptor.File.SerializedData.ToBase64()
        });
        _ = await registry.RegisterSchemaAsync("deps/left.proto", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = registeredLeft.Schema.SchemaString,
            References = registeredLeft.Schema.References!
                .Select(static reference => new SchemaReference
                {
                    Name = reference.Name,
                    Subject = reference.Subject,
                    Version = reference.Name == "shared/base.proto" ? 2 : reference.Version
                })
                .ToArray()
        });
        SchemaReference[] references = registered.Schema.References!
            .Select(static reference => new SchemaReference
            {
                Name = reference.Name,
                Subject = reference.Subject,
                Version = reference.Name == "deps/left.proto" ? 2 : reference.Version
            })
            .ToArray();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = registered.Schema.SchemaString,
            References = references
        });
        var config = new ProtobufSerializerConfig { UseSchemaId = schemaId };
        await using var serializer = new ProtobufSchemaRegistrySerializer<ReferenceGraphMessage>(registry, config);
        var destination = new ArrayBufferWriter<byte>();

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            serializer.Serialize(new ReferenceGraphMessage(), ref destination, CreateContext());
            return Task.CompletedTask;
        });

        await Assert.That(exception!.Message).Contains("does not match Protobuf message type");
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serialize_Header_RequiresHeadersCollection()
    {
        var registry = new MockSchemaRegistryClient();
        await registry.RegisterSchemaAsync("identity-value", CreateSchema());
        var config = new ProtobufSerializerConfig
        {
            AutoRegisterSchemas = false,
            SchemaIdStrategy = SchemaIdSerializerStrategy.Header
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(registry, config);
        var destination = new ArrayBufferWriter<byte>();

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            serializer.Serialize(new TestMessage(), ref destination, CreateContext());
            return Task.CompletedTask;
        });

        await Assert.That(exception!.Message).Contains("Headers collection");
        await Assert.That(destination.WrittenCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(SchemaIdDeserializerStrategy.Dual)]
    [Arguments(SchemaIdDeserializerStrategy.Header)]
    public async Task Deserialize_Header_RoundTripsGuidIdentity(SchemaIdDeserializerStrategy strategy)
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", CreateSchema());
        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("identity-value");
        var message = new TestMessage { Id = 91, Name = "guid", Value = 9.5 };
        SerializationContext context = CreateContext(headers: CreateIdentityHeaders(Guid.Parse(registered.Guid!), [0]));
        var config = new ProtobufDeserializerConfig { SchemaIdStrategy = strategy };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        TestMessage result = deserializer.Deserialize(message.ToByteArray(), context);

        await Assert.That(result.Id).IsEqualTo(message.Id);
        await Assert.That(result.Name).IsEqualTo(message.Name);
        await Assert.That(schemaId).IsEqualTo(registered.Id);
        await Assert.That(registry.LastGetSchemaByGuidCancellationToken.CanBeCanceled).IsTrue();
    }

    [Test]
    public async Task Deserialize_Header_ValidationOnly_DoesNotRequireConsumerSubject()
    {
        var identityGuid = Guid.NewGuid();
        Schema schema = CreateSchema();
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();
        registry.GetSchemaByGuidAsync(
                identityGuid.ToString("D"),
                null,
                Arg.Is<CancellationToken>(static token => token.CanBeCanceled))
            .Returns(schema);
        var message = new TestMessage { Id = 92, Name = "record-name-subject" };
        Headers headers = CreateIdentityHeaders(identityGuid, [0]);
        var config = new ProtobufDeserializerConfig
        {
            SchemaIdStrategy = SchemaIdDeserializerStrategy.Header
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        TestMessage result = deserializer.Deserialize(message.ToByteArray(), CreateContext(headers: headers));

        await Assert.That(result.Id).IsEqualTo(message.Id);
        await Assert.That(result.Name).IsEqualTo(message.Name);
        await registry.DidNotReceive().LookupSchemaAsync(
            Arg.Any<string>(),
            Arg.Any<Schema>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false, new byte[] { 4, 2, 0 })]
    [Arguments(true, new byte[] { 2, 1, 0 })]
    public async Task Deserialize_Header_PreservesEveryMessageIndexEncoding(
        bool deprecated,
        byte[] messageIndexes)
    {
        var registry = new MockSchemaRegistryClient();
        await registry.RegisterSchemaAsync("identity-value", CreateSchema());
        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("identity-value");
        var message = new TestMessage { Id = 17, Name = "nested" };
        SerializationContext context = CreateContext(
            headers: CreateIdentityHeaders(Guid.Parse(registered.Guid!), messageIndexes));
        var config = new ProtobufDeserializerConfig
        {
            SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
            UseDeprecatedFormat = deprecated
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        TestMessage result = deserializer.Deserialize(message.ToByteArray(), context);

        await Assert.That(result.Id).IsEqualTo(message.Id);
        await Assert.That(result.Name).IsEqualTo(message.Name);
    }

    [Test]
    public async Task Deserialize_Dual_FallsBackToPrefix()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", CreateSchema());
        var message = new TestMessage { Id = 22 };
        byte[] payload = CreatePrefixPayload(schemaId, message);
        var config = new ProtobufDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Dual };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        TestMessage result = deserializer.Deserialize(payload, CreateContext(headers: new Headers()));

        await Assert.That(result.Id).IsEqualTo(message.Id);
    }

    [Test]
    public async Task Deserialize_Header_UseLatestVersion_PreservesMigrationContext()
    {
        var registry = new MockSchemaRegistryClient();
        string subject = "identity-value";
        int writerId = await registry.RegisterSchemaAsync(subject, CreateSchema());
        int readerId = await registry.RegisterSchemaAsync(subject, CreateSchema());
        RegisteredSchema writer = await registry.GetSchemaBySubjectAsync(subject, "1");
        var replacement = new TestMessage { Id = 88, Name = "migrated" };
        var executor = new CapturingRuleExecutor(replacement.ToByteArray());
        SerializationContext context = CreateContext(
            headers: CreateIdentityHeaders(Guid.Parse(writer.Guid!), [0]));
        var config = new ProtobufDeserializerConfig
        {
            SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
            UseLatestVersion = true,
            RuleExecutor = executor
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        TestMessage result = deserializer.Deserialize(new TestMessage { Id = 1 }.ToByteArray(), context);

        await Assert.That(result.Id).IsEqualTo(replacement.Id);
        await Assert.That(result.Name).IsEqualTo(replacement.Name);
        await Assert.That(executor.Context).IsNotNull();
        await Assert.That(executor.Context!.SchemaId).IsEqualTo(readerId);
        await Assert.That(executor.Context.Subject).IsEqualTo(subject);
        await Assert.That(writerId).IsNotEqualTo(readerId);
    }

    [Test]
    public async Task Deserialize_Header_DistinctGuidsResolveSubjectsIndependently()
    {
        Schema firstSchema = CreateSchema();
        var secondSchema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = ReferenceGraphMessage.Descriptor.File.SerializedData.ToBase64()
        };
        var registry = new MockSchemaRegistryClient();
        await registry.RegisterSchemaAsync("identity-first", firstSchema);
        await registry.RegisterSchemaAsync("identity-second", secondSchema);
        RegisteredSchema firstRegistered = await registry.GetSchemaBySubjectAsync("identity-first");
        RegisteredSchema secondRegistered = await registry.GetSchemaBySubjectAsync("identity-second");
        var firstGuid = Guid.Parse(firstRegistered.Guid!);
        var secondGuid = Guid.Parse(secondRegistered.Guid!);
        var subjectStrategy = new SequencedSubjectNameStrategy("identity-first", "identity-second");
        var config = new ProtobufDeserializerConfig
        {
            SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
            CustomSubjectNameStrategy = subjectStrategy,
            RuleExecutor = new CapturingRuleExecutor(new TestMessage { Id = 42 }.ToByteArray())
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        _ = deserializer.Deserialize(
            new TestMessage { Id = 1 }.ToByteArray(),
            CreateContext(headers: CreateIdentityHeaders(firstGuid, [0])));
        _ = deserializer.Deserialize(
            new TestMessage { Id = 2 }.ToByteArray(),
            CreateContext(headers: CreateIdentityHeaders(secondGuid, [0])));

        await Assert.That(subjectStrategy.CallCount).IsEqualTo(2);
    }

    [Test]
    public async Task Deserialize_Prefix_IgnoresIdentityHeader()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", CreateSchema());
        var message = new TestMessage { Id = 23 };
        Headers headers = CreateIdentityHeaders(Guid.NewGuid(), [0]);
        var config = new ProtobufDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Prefix };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        TestMessage result = deserializer.Deserialize(CreatePrefixPayload(schemaId, message), CreateContext(headers: headers));

        await Assert.That(result.Id).IsEqualTo(message.Id);
    }

    [Test]
    public async Task Deserialize_Header_RejectsMissingIdentity()
    {
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();
        var config = new ProtobufDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        InvalidDataException? exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Task.FromResult(deserializer.Deserialize(new TestMessage().ToByteArray(), CreateContext())));

        await Assert.That(exception!.Message).Contains("identity header is missing");
    }

    [Test]
    public async Task Deserialize_Header_RejectsNonProtobufGuidSchema()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}"
        });
        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("identity-value");
        Headers headers = CreateIdentityHeaders(Guid.Parse(registered.Guid!), [0]);
        var config = new ProtobufDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.FromResult(deserializer.Deserialize(new TestMessage().ToByteArray(), CreateContext(headers: headers))));

        await Assert.That(exception!.Message).Contains("is not a Protobuf schema");
        await Assert.That(exception.Message).Contains(registered.Guid!);
        await Assert.That(schemaId).IsEqualTo(registered.Id);
    }

    [Test]
    public async Task Deserialize_Header_RejectsConflictingRegisteredGuid()
    {
        var identityGuid = Guid.NewGuid();
        Schema schema = CreateSchema();
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();
        registry.GetSchemaByGuidAsync(
                identityGuid.ToString("D"),
                null,
                Arg.Is<CancellationToken>(static token => token.CanBeCanceled))
            .Returns(schema);
        registry.LookupSchemaAsync(
                "identity-value",
                schema,
                true,
                false,
                Arg.Is<CancellationToken>(static token => token.CanBeCanceled))
            .Returns(new RegisteredSchema
            {
                Id = 7,
                Guid = Guid.NewGuid().ToString("D"),
                Subject = "identity-value",
                Version = 1,
                Schema = schema
            });
        Headers headers = CreateIdentityHeaders(identityGuid, [0]);
        var config = new ProtobufDeserializerConfig
        {
            SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
            RuleExecutor = new CapturingRuleExecutor(new TestMessage().ToByteArray())
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        InvalidDataException? exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Task.FromResult(deserializer.Deserialize(new TestMessage().ToByteArray(), CreateContext(headers: headers))));

        await Assert.That(exception!.Message).Contains("conflicting GUID");
        await Assert.That(exception.Message).Contains("identity-value");
    }

    [Test]
    public async Task Deserialize_Header_RejectsTrailingMessageIndexData()
    {
        var registry = new MockSchemaRegistryClient();
        await registry.RegisterSchemaAsync("identity-value", CreateSchema());
        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("identity-value");
        Headers headers = CreateIdentityHeaders(Guid.Parse(registered.Guid!), [0, 42]);
        var config = new ProtobufDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);

        InvalidDataException? exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Task.FromResult(deserializer.Deserialize(new TestMessage().ToByteArray(), CreateContext(headers: headers))));

        await Assert.That(exception!.Message).Contains("trailing message-index data");
    }

    [Test]
    public async Task Deserialize_LiveHeaderRouting_UsesReservedSlotWithManyHeaders()
    {
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();
        var config = new ProtobufDeserializerConfig
        {
            SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
            SkipSchemaValidation = true
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);
        var message = new TestMessage { Id = 31, Name = "routed" };
        Header identity = CreateIdentityHeaders(Guid.NewGuid(), [0])[0];
        var headers = new Header[33];
        for (int index = 0; index < 32; index++)
        {
            headers[index] = new Header($"noise-{index}", ReadOnlyMemory<byte>.Empty);
        }

        headers[32] = identity;
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create<string, TestMessage>(null, deserializer)!;
        var lookup = new RecordHeaderRoutingLookup(
            plan,
            headers,
            headers.Length,
            firstIndex: 0,
            secondIndex: 33,
            routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);

        TestMessage result = RecordHeaderDeserializer.Deserialize(
            deserializer,
            message.ToByteArray(),
            CreateContext(),
            in lookup);

        await Assert.That(result.Id).IsEqualTo(message.Id);
        await Assert.That(result.Name).IsEqualTo(message.Name);
    }

    [Test]
    public async Task Prepare_Header_SkipSchemaValidation_DoesNotResolveGuidSchema()
    {
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();
        var config = new ProtobufDeserializerConfig
        {
            SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
            SkipSchemaValidation = true
        };
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, config);
        var message = new TestMessage { Id = 37, Name = "registry-unavailable" };
        Header? identityHeader = CreateIdentityHeaders(Guid.NewGuid(), [0])
            .GetFirst(SchemaIdentityHeaderNames.Value)!;
        RecordHeaderRoutingLookup lookup = CreateRoutingLookup(deserializer, identityHeader);
        SerializationContext context = CreateContext();
        var preparer = (IRecordHeaderAsyncDeserializerPreparer<TestMessage>)deserializer;

        ValueTask preparation = preparer.PrepareAsync(
            message.ToByteArray(),
            context,
            lookup,
            CancellationToken.None);
        bool prepared = preparer.TryDeserialize(
            message.ToByteArray(),
            context,
            in lookup,
            out TestMessage result);

        await Assert.That(preparation.IsCompletedSuccessfully).IsTrue();
        await preparation;
        await Assert.That(prepared).IsTrue();
        await Assert.That(result.Id).IsEqualTo(message.Id);
        await Assert.That(result.Name).IsEqualTo(message.Name);
        await Assert.That(registry.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task RoutedPreparation_Dual_DeserializesPrefixButPreparesIdentityHeader()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("identity-value", CreateSchema());
        RegisteredSchema registered = await registry.GetSchemaBySubjectAsync("identity-value");
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(
            registry,
            new ProtobufDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Dual });
        var preparer = (IRecordHeaderAsyncDeserializerPreparer<TestMessage>)deserializer;
        RecordHeaderRoutingLookup prefixLookup = CreateRoutingLookup<TestMessage>(deserializer, identityHeader: null);
        Header? identityHeader = CreateIdentityHeaders(Guid.Parse(registered.Guid!), [0])
            .GetFirst(SchemaIdentityHeaderNames.Value)!;
        RecordHeaderRoutingLookup headerLookup = CreateRoutingLookup(deserializer, identityHeader);

        bool prefixPrepared = preparer.TryDeserialize(
            CreatePrefixPayload(schemaId, new TestMessage()),
            CreateContext(),
            in prefixLookup,
            out _);
        bool headerPrepared = preparer.TryDeserialize(
            new TestMessage().ToByteArray(),
            CreateContext(),
            in headerLookup,
            out _);

        await Assert.That(prefixPrepared).IsTrue();
        await Assert.That(headerPrepared).IsFalse();
    }

    [Test]
    public async Task Constructors_RejectUnknownIdentityStrategies()
    {
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();

        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Task.FromResult(
            new ProtobufSchemaRegistrySerializer<TestMessage>(registry, new ProtobufSerializerConfig
            {
                SchemaIdStrategy = (SchemaIdSerializerStrategy)99
            })));
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Task.FromResult(
            new ProtobufSchemaRegistryDeserializer<TestMessage>(registry, new ProtobufDeserializerConfig
            {
                SchemaIdStrategy = (SchemaIdDeserializerStrategy)99
            })));
    }

    [Test]
    public async Task Serializer_RejectsNegativeExplicitId()
    {
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();

        ArgumentOutOfRangeException? exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Task.FromResult(
            new ProtobufSchemaRegistrySerializer<TestMessage>(registry, new ProtobufSerializerConfig
            {
                UseSchemaId = -1
            })));

        await Assert.That(exception!.ParamName).IsEqualTo("useSchemaId");
    }

    [Test]
    public async Task Serialize_UseLatestVersion_Prefix_WritesIndexesOfLatestSchema()
    {
        var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "identity-value",
            CreateSchemaWithLeadingMessages("Envelope"));
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            registry,
            new ProtobufSerializerConfig { AutoRegisterSchemas = false, UseLatestVersion = true });
        var message = new TestMessage { Id = 3, Name = "latest" };
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(message, ref destination, CreateContext());

        byte[] written = destination.WrittenMemory.ToArray();
        byte[] expectedIndexes = VarintEncoder.EncodeMessageIndexes([1]);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(written.AsSpan(1, 4))).IsEqualTo(schemaId);
        await Assert.That(written[5..(5 + expectedIndexes.Length)]).IsEquivalentTo(expectedIndexes);
        await Assert.That(written[(5 + expectedIndexes.Length)..]).IsEquivalentTo(message.ToByteArray());
    }

    [Test]
    public async Task Serialize_UseLatestVersion_Header_WritesIndexesOfLatestSchema()
    {
        var registry = new MockSchemaRegistryClient();
        await registry.RegisterSchemaAsync("identity-value", CreateSchemaWithLeadingMessages("Envelope", "Audit"));
        SerializationContext context = CreateContext(headers: new Headers());
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            registry,
            new ProtobufSerializerConfig
            {
                AutoRegisterSchemas = false,
                UseLatestVersion = true,
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new TestMessage { Id = 4 }, ref destination, context);

        byte[] expectedIndexes = VarintEncoder.EncodeMessageIndexes([2]);
        ReadOnlyMemory<byte> header = context.Headers!.GetFirst(SchemaIdentityHeaderNames.Value)!.Value.Value;
        await Assert.That(header.Span[17..].ToArray()).IsEquivalentTo(expectedIndexes);
    }

    [Test]
    public async Task Serialize_UseLatestVersion_TextSchema_ResolvesIndexesFromSerializedFormat()
    {
        Schema serialized = CreateSchemaWithLeadingMessages("Envelope");
        IFormattedSchemaRegistryClient registry = Substitute.For<IFormattedSchemaRegistryClient>();
        registry.GetSchemaBySubjectAsync("identity-value", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RegisteredSchema
            {
                Id = 21,
                Subject = "identity-value",
                Version = 3,
                Schema = new Schema
                {
                    SchemaType = SchemaType.Protobuf,
                    SchemaString = "syntax = \"proto3\"; package dekaf.tests; message Envelope {} message TestMessage {}"
                }
            });
        registry.GetSchemaBySubjectWithFormatAsync(
                "identity-value",
                "3",
                true,
                "serialized",
                Arg.Any<CancellationToken>())
            .Returns(new RegisteredSchema
            {
                Id = 21,
                Subject = "identity-value",
                Version = 3,
                Schema = serialized
            });
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            registry,
            new ProtobufSerializerConfig { AutoRegisterSchemas = false, UseLatestVersion = true });
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new TestMessage { Id = 5 }, ref destination, CreateContext());

        byte[] expectedIndexes = VarintEncoder.EncodeMessageIndexes([1]);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5])).IsEqualTo(21);
        await Assert.That(destination.WrittenSpan.Slice(5, expectedIndexes.Length).ToArray())
            .IsEquivalentTo(expectedIndexes);
    }

    [Test]
    public async Task Serialize_UseLatestVersion_NestedMessage_WritesFullIndexPathOfLatestSchema()
    {
        Google.Protobuf.Reflection.FileDescriptorProto proto = NestedIndexOuter.Types.Target.Descriptor.File.ToProto();
        proto.MessageType.Insert(0, new Google.Protobuf.Reflection.DescriptorProto { Name = "Leading" });
        proto.MessageType[1].NestedType.Insert(0, new Google.Protobuf.Reflection.DescriptorProto { Name = "Sibling" });
        var registry = new MockSchemaRegistryClient();
        await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = proto.ToByteString().ToBase64()
        });
        await using var serializer = new ProtobufSchemaRegistrySerializer<NestedIndexOuter.Types.Target>(
            registry,
            new ProtobufSerializerConfig { AutoRegisterSchemas = false, UseLatestVersion = true });
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize(new NestedIndexOuter.Types.Target { Id = 6 }, ref destination, CreateContext());

        byte[] expectedIndexes = VarintEncoder.EncodeMessageIndexes([1, 1]);
        await Assert.That(destination.WrittenSpan.Slice(5, expectedIndexes.Length).ToArray())
            .IsEquivalentTo(expectedIndexes);
    }

    [Test]
    public async Task Serialize_UseLatestVersion_SchemaWithoutMessage_Throws()
    {
        var registry = new MockSchemaRegistryClient();
        Google.Protobuf.Reflection.FileDescriptorProto proto = TestMessage.Descriptor.File.ToProto();
        proto.MessageType[0].Name = "OtherMessage";
        await registry.RegisterSchemaAsync("identity-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = proto.ToByteString().ToBase64()
        });
        await using var serializer = new ProtobufSchemaRegistrySerializer<TestMessage>(
            registry,
            new ProtobufSerializerConfig { AutoRegisterSchemas = false, UseLatestVersion = true });

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        {
            var destination = new ArrayBufferWriter<byte>();
            serializer.Serialize(new TestMessage(), ref destination, CreateContext());
            return Task.CompletedTask;
        });

        await Assert.That(exception!.Message).Contains("does not declare Protobuf message type 'dekaf.tests.TestMessage'");
    }

    private static Schema CreateSchemaWithLeadingMessages(params string[] leadingMessages)
    {
        Google.Protobuf.Reflection.FileDescriptorProto proto = TestMessage.Descriptor.File.ToProto();
        for (int index = leadingMessages.Length - 1; index >= 0; index--)
        {
            proto.MessageType.Insert(0, new Google.Protobuf.Reflection.DescriptorProto { Name = leadingMessages[index] });
        }

        return new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = proto.ToByteString().ToBase64()
        };
    }

    private static Schema CreateSchema()
    {
        return new()
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = TestMessage.Descriptor.File.SerializedData.ToBase64()
        };
    }

    private static async Task<RegisteredSchema> RegisterReferenceGraphAsync(MockSchemaRegistryClient registry)
    {
        await using var serializer = new ProtobufSchemaRegistrySerializer<ReferenceGraphMessage>(registry);
        var destination = new ArrayBufferWriter<byte>();
        serializer.Serialize(new ReferenceGraphMessage(), ref destination, new SerializationContext
        {
            Topic = "graph",
            Component = SerializationComponent.Value
        });
        return await registry.GetSchemaBySubjectAsync("graph-value");
    }

    private static SerializationContext CreateContext(Headers? headers = null)
    {
        return new()
        {
            Topic = "identity",
            Component = SerializationComponent.Value,
            Headers = headers
        };
    }

    private static Headers CreateIdentityHeaders(Guid schemaGuid, ReadOnlySpan<byte> messageIndexes)
    {
        byte[] frame = new byte[17 + messageIndexes.Length];
        frame[0] = 1;
        _ = schemaGuid.TryWriteBytes(frame.AsSpan(1, 16), bigEndian: true, out _);
        messageIndexes.CopyTo(frame.AsSpan(17));
        return new Headers().Add(SchemaIdentityHeaderNames.Value, frame);
    }

    private static RecordHeaderRoutingLookup CreateRoutingLookup<T>(
        IDeserializer<T> deserializer,
        Header? identityHeader)
    {
        Header[]? headers = identityHeader is null ? null : [identityHeader.Value];
        RecordHeaderRoutingPlan plan = RecordHeaderRoutingPlan.Create<string, T>(null, deserializer)!;
        return new RecordHeaderRoutingLookup(
            plan,
            headers,
            headers?.Length ?? 0,
            firstIndex: 0,
            secondIndex: identityHeader is null ? 0 : 1,
            routedHeaderTailOffset: RecordHeaderRoutingPlan.FullyIndexedWithoutTail);
    }

    private static byte[] CreatePrefixPayload(int schemaId, TestMessage message)
    {
        byte[] protobuf = message.ToByteArray();
        byte[] payload = new byte[6 + protobuf.Length];
        payload[0] = 0;
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(1, 4), schemaId);
        payload[5] = 0;
        protobuf.CopyTo(payload.AsSpan(6));
        return payload;
    }

    private sealed class CapturingRuleExecutor(byte[] replacement) : ISchemaRegistryRuleExecutor
    {
        internal SchemaRegistryRuleContext? Context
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
            return replacement;
        }
    }

    private sealed class SequencedSubjectNameStrategy(params string[] subjects) : ISubjectNameStrategy
    {
        private int _callCount;

        internal int CallCount => Volatile.Read(ref _callCount);

        public string GetSubjectName(string topic, string? recordType, bool isKey)
        {
            int index = Interlocked.Increment(ref _callCount) - 1;
            return subjects[index];
        }
    }
}
