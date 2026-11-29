using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Json;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaIdentityFramingTests
{
    private static readonly Guid s_schemaGuid = Guid.Parse("89791762-2336-4186-9674-299b90a802e2");

    private static readonly byte[] s_guidVector =
    [
        0x01, 0x89, 0x79, 0x17, 0x62, 0x23, 0x36, 0x41, 0x86,
        0x96, 0x74, 0x29, 0x9b, 0x90, 0xa8, 0x02, 0xe2
    ];

    [Test]
    public async Task ResolvedSchemaContext_EqualityUsesPublicContract()
    {
        var schema = new Schema { SchemaString = "string" };
        var first = new ResolvedSchemaContext("subject", 42, schema)
        {
            SchemaGuidFrame = SchemaIdentityFraming.CreateSchemaGuidFrame(s_schemaGuid)
        };
        var second = new ResolvedSchemaContext("subject", 42, schema)
        {
            SchemaGuidFrame = SchemaIdentityFraming.CreateSchemaGuidFrame(s_schemaGuid)
        };
        (string subject, int schemaId, Schema resolvedSchema) = first;
        var reconstructed = new ResolvedSchemaContext(subject, schemaId, resolvedSchema);

        await Assert.That(first).IsEqualTo(second);
        await Assert.That(first == second).IsTrue();
        await Assert.That(first.GetHashCode()).IsEqualTo(second.GetHashCode());
        await Assert.That(first).IsEqualTo(reconstructed);
    }

    [Test]
    public async Task SerializerStrategy_DefaultMatchesConfluentPrefix()
    {
        int prefixValue = (int)SchemaIdSerializerStrategy.Prefix;
        int headerValue = (int)SchemaIdSerializerStrategy.Header;

        await Assert.That(prefixValue).IsEqualTo(0);
        await Assert.That(headerValue).IsEqualTo(1);
    }

    [Test]
    public async Task JsonSerializerConfig_SchemaIdentityDefaultsMatchConfluent()
    {
        var config = new JsonSchemaSerializerConfig();

        await Assert.That(config.UseSchemaId).IsNull();
        await Assert.That(config.SchemaIdStrategy).IsEqualTo(SchemaIdSerializerStrategy.Prefix);
        await Assert.That(config.AutoRegisterSchemas).IsTrue();
        await Assert.That(config.UseLatestVersion).IsFalse();
        await Assert.That(new SchemaRegistryDeserializerConfig().SchemaIdStrategy)
            .IsEqualTo(SchemaIdDeserializerStrategy.Dual);
    }

    [Test]
    public async Task JsonReflectionOverloads_PositionalNullSelectJsonOptions()
    {
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            "{\"type\":\"string\"}",
            null);
        await using var configuredSerializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            "{\"type\":\"string\"}",
            null,
            new JsonSchemaSerializerConfig());
        ProducerBuilder<string, string> producerBuilder = Kafka.CreateProducer<string, string>()
            .UseJsonSchemaRegistry(registry, "{\"type\":\"string\"}", null);
        ProducerBuilder<string, string> configuredProducerBuilder = Kafka.CreateProducer<string, string>()
            .UseJsonSchemaRegistry(
                registry,
                "{\"type\":\"string\"}",
                null,
                new JsonSchemaSerializerConfig());
        ConsumerBuilder<string, string> consumerBuilder = Kafka.CreateConsumer<string, string>()
            .UseJsonSchemaRegistry(registry, null);
        ConsumerBuilder<string, string> configuredConsumerBuilder = Kafka.CreateConsumer<string, string>()
            .UseJsonSchemaRegistry(registry, null, new SchemaRegistryDeserializerConfig());

        await Assert.That(serializer).IsNotNull();
        await Assert.That(configuredSerializer).IsNotNull();
        await Assert.That(producerBuilder).IsNotNull();
        await Assert.That(configuredProducerBuilder).IsNotNull();
        await Assert.That(consumerBuilder).IsNotNull();
        await Assert.That(configuredConsumerBuilder).IsNotNull();
    }

    [Test]
    public async Task JsonSerializer_UseSchemaId_TakesPrecedenceOverLatestAndRegistration()
    {
        const string SchemaText = "{\"type\":\"string\"}";
        using var registry = new MockSchemaRegistryClient();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = SchemaText };
        int explicitId = await registry.RegisterSchemaAsync("json-explicit-value", schema);
        _ = await registry.RegisterSchemaAsync("json-explicit-value", schema);
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            SchemaText,
            jsonOptions: null,
            new JsonSchemaSerializerConfig
            {
                UseSchemaId = explicitId,
                UseLatestVersion = true,
                AutoRegisterSchemas = true
            });
        await serializer.PrepareAsync("json-explicit", "value");
        var destination = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = "json-explicit",
            Component = SerializationComponent.Value
        };

        serializer.Serialize("value", ref destination, context);

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5])).IsEqualTo(explicitId);
    }

    [Test]
    public void JsonSerializer_NegativeUseSchemaId_Throws()
    {
        using var registry = new MockSchemaRegistryClient();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            var serializer = new JsonSchemaRegistrySerializer<string>(
                registry,
                "{\"type\":\"string\"}",
                jsonOptions: null,
                new JsonSchemaSerializerConfig { UseSchemaId = -1 });
            GC.KeepAlive(serializer);
        });
    }

    [Test]
    public async Task JsonSerializer_UseSchemaIdWithAvroSchema_Throws()
    {
        const string Topic = "json-wrong-format";
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            $"{Topic}-value",
            new Schema { SchemaType = SchemaType.Avro, SchemaString = "\"string\"" });
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            "{\"type\":\"string\"}",
            jsonOptions: null,
            new JsonSchemaSerializerConfig { UseSchemaId = schemaId });

        await Assert.That(async () => await serializer.PrepareAsync(Topic, "value"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task JsonSerializer_UseSchemaIdWithDifferentJsonSchema_Throws()
    {
        const string Topic = "json-wrong-schema";
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            $"{Topic}-value",
            new Schema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"integer\"}" });
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            "{\"type\":\"string\"}",
            jsonOptions: null,
            new JsonSchemaSerializerConfig { UseSchemaId = schemaId });

        await Assert.That(async () => await serializer.PrepareAsync(Topic, "value"))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("does not match");
    }

    [Test]
    public async Task JsonSerializer_UseSchemaIdWithReferences_AcceptsMatchingRootSchema()
    {
        const string Topic = "json-references";
        const string SchemaText = "{\"$ref\":\"shared.json\"}";
        using var registry = new MockSchemaRegistryClient();
        _ = await registry.RegisterSchemaAsync(
            "shared-contract",
            new Schema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"string\"}" });
        int schemaId = await registry.RegisterSchemaAsync(
            $"{Topic}-value",
            new Schema
            {
                SchemaType = SchemaType.Json,
                SchemaString = SchemaText,
                References =
                [
                    new SchemaReference
                    {
                        Name = "shared.json",
                        Subject = "shared-contract",
                        Version = 1
                    }
                ]
            });
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            SchemaText,
            jsonOptions: null,
            new JsonSchemaValidationOptions
            {
                ValidatorFactory = new StreamingJsonSchemaValidatorFactory(registry),
                Mode = JsonSchemaValidationMode.Serialize
            },
            new JsonSchemaSerializerConfig { UseSchemaId = schemaId });
        await serializer.PrepareAsync(Topic, "value");
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize("value", ref destination, new SerializationContext
        {
            Topic = Topic,
            Component = SerializationComponent.Value
        });

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(destination.WrittenSpan[1..5]))
            .IsEqualTo(schemaId);
    }

    [Test]
    public async Task JsonSerializer_LookupRetainsRegisteredRuleMetadata()
    {
        const string Topic = "json-rules-lookup";
        const string SchemaText = "{\"type\":\"string\"}";
        using var registry = new MockSchemaRegistryClient
        {
            LookupRequiresRuleSetPresenceMatch = true
        };
        _ = await registry.RegisterSchemaAsync(
            $"{Topic}-value",
            new Schema
            {
                SchemaType = SchemaType.Json,
                SchemaString = SchemaText,
                RuleSet = new SchemaRuleSet { DomainRules = [] }
            });
        var ruleExecutor = new CapturingRuleExecutor();
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            SchemaText,
            jsonOptions: null,
            new JsonSchemaSerializerConfig
            {
                AutoRegisterSchemas = false,
                RuleExecutor = ruleExecutor
            });
        await serializer.PrepareAsync(Topic, "value");
        var destination = new ArrayBufferWriter<byte>();

        serializer.Serialize("value", ref destination, new SerializationContext
        {
            Topic = Topic,
            Component = SerializationComponent.Value
        });

        await Assert.That(ruleExecutor.Schema?.RuleSet).IsNotNull();
    }

    [Test]
    public async Task JsonSerializer_LookupWithOnlyAvroSchema_ThrowsNotFound()
    {
        const string Topic = "json-lookup-wrong-format";
        using var registry = new MockSchemaRegistryClient();
        _ = await registry.RegisterSchemaAsync(
            $"{Topic}-value",
            new Schema { SchemaType = SchemaType.Avro, SchemaString = "\"string\"" });
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            "{\"type\":\"string\"}",
            jsonOptions: null,
            new JsonSchemaSerializerConfig { AutoRegisterSchemas = false });

        await Assert.That(async () => await serializer.PrepareAsync(Topic, "value"))
            .Throws<SchemaRegistryException>()
            .WithMessageContaining("Schema not found");
    }

    [Arguments(false)]
    [Arguments(true)]
    [Test]
    public async Task JsonSerializer_AsyncSubjectLookup_DoesNotRegister(bool useTypeInfo)
    {
        const string Subject = "json-async-lookup-value";
        const string SchemaText = "{\"type\":\"string\"}";
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            Subject,
            new Schema { SchemaType = SchemaType.Json, SchemaString = SchemaText });
        var strategy = new FixedAsyncSubjectNameStrategy(Subject);
        JsonSchemaRegistrySerializer<string> serializer = useTypeInfo
            ? new JsonSchemaRegistrySerializer<string>(
                registry,
                strategy,
                SchemaText,
                (System.Text.Json.Serialization.Metadata.JsonTypeInfo<string>)System.Text.Json.JsonSerializerOptions.Default.GetTypeInfo(typeof(string)),
                autoRegisterSchemas: false)
            : new JsonSchemaRegistrySerializer<string>(
                registry,
                strategy,
                SchemaText,
                jsonOptions: null,
                autoRegisterSchemas: false);
        await using (serializer)
        {
            ResolvedSchemaContext resolved = await serializer.PrepareAsync("ignored", "value");

            await Assert.That(resolved.SchemaId).IsEqualTo(schemaId);
            await Assert.That(registry.GetOrRegisterSchemaCallCount).IsEqualTo(0);
        }
    }

    [Test]
    public async Task JsonDeserializer_GuidSubjectsUseEachSchemaRecordName()
    {
        const string Topic = "json-guid-record-name";
        const string FirstSchemaText = "{\"type\":\"string\",\"title\":\"FirstRecord\"}";
        const string SecondSchemaText = "{\"type\":\"string\",\"title\":\"SecondRecord\"}";
        using var registry = new MockSchemaRegistryClient();
        int firstId = await registry.RegisterSchemaAsync(
            "FirstRecord",
            new Schema { SchemaType = SchemaType.Json, SchemaString = FirstSchemaText });
        int secondId = await registry.RegisterSchemaAsync(
            "SecondRecord",
            new Schema { SchemaType = SchemaType.Json, SchemaString = SecondSchemaText });
        await using var deserializer = new JsonSchemaRegistryDeserializer<string>(
            registry,
            jsonOptions: null,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                SubjectNameStrategy = SubjectNameStrategy.RecordName
            });

        string first = deserializer.Deserialize(
            Encoding.UTF8.GetBytes("\"first\""),
            CreateGuidHeaderContext(Topic, firstId));
        string second = deserializer.Deserialize(
            Encoding.UTF8.GetBytes("\"second\""),
            CreateGuidHeaderContext(Topic, secondId));

        await Assert.That(first).IsEqualTo("first");
        await Assert.That(second).IsEqualTo("second");
        await Assert.That(registry.LastGetSchemaByGuidCancellationToken.CanBeCanceled).IsTrue();
    }

    [Test]
    public async Task JsonDeserializer_GuidWithoutRulesDoesNotRequireProducerSubject()
    {
        const string SchemaText = "{\"type\":\"string\",\"title\":\"ProducerRecord\"}";
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "ProducerRecord",
            new Schema { SchemaType = SchemaType.Json, SchemaString = SchemaText });
        await using var deserializer = new JsonSchemaRegistryDeserializer<string>(
            registry,
            jsonOptions: null,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header
            });

        string result = deserializer.Deserialize(
            Encoding.UTF8.GetBytes("\"value\""),
            CreateGuidHeaderContext("consumer-topic", schemaId));

        await Assert.That(result).IsEqualTo("value");
        await Assert.That(registry.LookupSchemaCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task BoundedIdentityCache_EvictsOldestExactEntry()
    {
        var cache = new ConcurrentDictionary<int, object>();
        var evictionQueue = new ConcurrentQueue<KeyValuePair<int, object>>();
        int cachedCount = 0;

        for (int key = 1; key <= 3; key++)
        {
            cache[key] = new object();
            BoundedSchemaIdentityCache.RecordSuccessfulResolution(
                cache,
                evictionQueue,
                key,
                ref cachedCount,
                maxCachedEntries: 2);
        }

        await Assert.That(cachedCount).IsEqualTo(2);
        await Assert.That(cache.ContainsKey(1)).IsFalse();
        await Assert.That(cache.ContainsKey(2)).IsTrue();
        await Assert.That(cache.ContainsKey(3)).IsTrue();
    }

    [Test]
    public async Task JsonSerializer_HeaderStrategy_WritesExactGuidHeaderAndUnprefixedPayload()
    {
        const string SchemaText = "{\"type\":\"string\"}";
        using var registry = new MockSchemaRegistryClient();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = SchemaText };
        int schemaId = await registry.RegisterSchemaAsync("json-header-value", schema);
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            SchemaText,
            jsonOptions: null,
            new JsonSchemaSerializerConfig
            {
                AutoRegisterSchemas = false,
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        await serializer.PrepareAsync("json-header", "value");
        var destination = new ArrayBufferWriter<byte>();
        var headers = new Headers();
        var context = new SerializationContext
        {
            Topic = "json-header",
            Component = SerializationComponent.Value,
            Headers = headers
        };

        serializer.Serialize("value", ref destination, context);

        var expectedGuid = new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        byte[] expectedFrame = SchemaIdentityFraming.CreateSchemaGuidFrame(expectedGuid);
        await Assert.That(Encoding.UTF8.GetString(destination.WrittenSpan)).IsEqualTo("\"value\"");
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo(SchemaIdentityHeaderNames.Value);
        await Assert.That(headers[0].Value.ToArray()).IsEquivalentTo(expectedFrame);

        await using var deserializer = new JsonSchemaRegistryDeserializer<string>(
            registry,
            jsonOptions: null,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header
            });
        string result = deserializer.Deserialize(destination.WrittenMemory, context);
        await Assert.That(result).IsEqualTo("value");
    }

    [Test]
    public async Task JsonSerializer_PreparationAdmission_PreservesGuidHeaderFrame()
    {
        const string SchemaText = "{\"type\":\"string\"}";
        using var registry = new MockSchemaRegistryClient();
        var schema = new Schema { SchemaType = SchemaType.Json, SchemaString = SchemaText };
        int schemaId = await registry.RegisterSchemaAsync("json-admission-value", schema);
        await using var serializer = new JsonSchemaRegistrySerializer<string>(
            registry,
            SchemaText,
            jsonOptions: null,
            new JsonSchemaSerializerConfig
            {
                AutoRegisterSchemas = false,
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        var headers = new Headers();
        var context = new SerializationContext
        {
            Topic = "json-admission",
            Component = SerializationComponent.Value,
            Headers = headers
        };
        var admissionSerializer = (IAsyncSerializerPreparationAdmission<string>)serializer;
        SerializerPreparationAdmission admission = await admissionSerializer.PrepareForSerializationAsync("value", context);
        var destination = new ArrayBufferWriter<byte>();

        admissionSerializer.SerializePrepared("value", ref destination, context, in admission);

        var expectedGuid = new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        byte[] expectedFrame = SchemaIdentityFraming.CreateSchemaGuidFrame(expectedGuid);
        await Assert.That(Encoding.UTF8.GetString(destination.WrittenSpan)).IsEqualTo("\"value\"");
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo(SchemaIdentityHeaderNames.Value);
        await Assert.That(headers[0].Value.ToArray()).IsEquivalentTo(expectedFrame);
    }

    [Test]
    public async Task IdPrefix_MatchesConfluentWireVector()
    {
        byte[] destination = new byte[SchemaIdentityFraming.SchemaIdFrameSize];

        int written = SchemaIdentityFraming.WriteSchemaId(destination, 1);
        SchemaIdentity parsed = SchemaIdentityFraming.ReadPrefix(destination, out int payloadOffset);

        await Assert.That(written).IsEqualTo(5);
        await Assert.That(destination).IsEquivalentTo(new byte[] { 0, 0, 0, 0, 1 });
        await Assert.That(parsed).IsEqualTo(new SchemaIdentity(1));
        await Assert.That(payloadOffset).IsEqualTo(5);
    }

    [Test]
    public async Task GuidHeaderIdentity_MatchesConfluentNetworkOrderVector()
    {
        byte[] destination = new byte[SchemaIdentityFraming.SchemaGuidFrameSize];

        int written = SchemaIdentityFraming.WriteSchemaGuid(destination, s_schemaGuid);
        var identityHeader = new Header(SchemaIdentityHeaderNames.Value, destination);
        SchemaIdentity parsed = SchemaIdentityFraming.ReadHeader(in identityHeader, out ReadOnlyMemory<byte> trailingHeaderData);

        await Assert.That(written).IsEqualTo(17);
        await Assert.That(destination).IsEquivalentTo(s_guidVector);
        await Assert.That(parsed).IsEqualTo(new SchemaIdentity(s_schemaGuid));
        await Assert.That(trailingHeaderData.IsEmpty).IsTrue();
    }

    [Test]
    [Arguments(SerializationComponent.Key, SchemaIdentityHeaderNames.Key)]
    [Arguments(SerializationComponent.Value, SchemaIdentityHeaderNames.Value)]
    public async Task HeaderStrategy_UsesConfluentHeaderName(
        SerializationComponent component,
        string expectedName)
    {
        byte[] encoded = SchemaIdentityFraming.CreateSchemaGuidFrame(s_schemaGuid);

        Header identityHeader = SchemaIdentityFraming.CreateSchemaGuidHeader(component, encoded);
        SchemaIdentity parsed = SchemaIdentityFraming.ReadHeader(in identityHeader, out _);

        await Assert.That(identityHeader.Key).IsEqualTo(expectedName);
        await Assert.That(identityHeader.Value.ToArray()).IsEquivalentTo(s_guidVector);
        await Assert.That(parsed).IsEqualTo(new SchemaIdentity(s_schemaGuid));
    }

    [Test]
    public async Task HeaderStrategy_PreservesTrailingProtobufIndexes()
    {
        byte[] headerValue = new byte[s_guidVector.Length + 3];
        s_guidVector.CopyTo(headerValue, 0);
        headerValue[^3] = 0x04;
        headerValue[^2] = 0x02;
        headerValue[^1] = 0x00;
        var identityHeader = new Header(SchemaIdentityHeaderNames.Value, headerValue);

        _ = SchemaIdentityFraming.ReadHeader(
            in identityHeader,
            out ReadOnlyMemory<byte> trailingHeaderData);

        await Assert.That(trailingHeaderData.ToArray()).IsEquivalentTo(new byte[] { 4, 2, 0 });
    }

    [Test]
    public async Task DualStrategy_HeaderWinsAndPayloadRemainsUnchanged()
    {
        var identityHeader = new Header(
            SchemaIdentityHeaderNames.Value,
            SchemaIdentityFraming.CreateSchemaGuidFrame(s_schemaGuid));
        byte[] payloadWithDifferentPrefix = [0, 0, 0, 0, 42, 7, 8];

        SchemaIdentity parsed = SchemaIdentityFraming.Read(
            payloadWithDifferentPrefix,
            identityHeader,
            SchemaIdDeserializerStrategy.Dual,
            out int payloadOffset,
            out _);

        await Assert.That(parsed).IsEqualTo(new SchemaIdentity(s_schemaGuid));
        await Assert.That(payloadOffset).IsEqualTo(0);
    }

    [Test]
    public async Task DualStrategy_MissingHeaderFallsBackToPrefix()
    {
        byte[] payload = [0, 0, 0, 0, 42, 7, 8];

        SchemaIdentity parsed = SchemaIdentityFraming.Read(
            payload,
            identityHeader: null,
            SchemaIdDeserializerStrategy.Dual,
            out int payloadOffset,
            out _);

        await Assert.That(parsed).IsEqualTo(new SchemaIdentity(42));
        await Assert.That(payloadOffset).IsEqualTo(5);
    }

    [Test]
    public void DualStrategy_MalformedHeader_DoesNotFallBackToPrefix()
    {
        var identityHeader = new Header(SchemaIdentityHeaderNames.Value, new byte[] { 1, 2, 3 });
        byte[] validPrefix = [0, 0, 0, 0, 42, 7, 8];

        Assert.Throws<InvalidDataException>(() => SchemaIdentityFraming.Read(
            validPrefix,
            identityHeader,
            SchemaIdDeserializerStrategy.Dual,
            out _,
            out _));
    }

    [Test]
    [Arguments(SchemaIdDeserializerStrategy.Header)]
    [Arguments(SchemaIdDeserializerStrategy.Dual)]
    public void HeaderStrategies_IdFrame_ThrowsWithoutReadingPrefix(
        SchemaIdDeserializerStrategy strategy)
    {
        byte[] idFrame = [0, 0, 0, 0, 7];
        var identityHeader = new Header(SchemaIdentityHeaderNames.Value, idFrame);
        byte[] validPrefix = [0, 0, 0, 0, 42, 7, 8];

        Assert.Throws<InvalidDataException>(() => SchemaIdentityFraming.Read(
            validPrefix,
            identityHeader,
            strategy,
            out _,
            out _));
    }

    [Test]
    [Arguments(SchemaIdDeserializerStrategy.Prefix, 5)]
    [Arguments(SchemaIdDeserializerStrategy.Header, 0)]
    public async Task ExplicitStrategy_ReturnsExpectedPayloadOffset(
        SchemaIdDeserializerStrategy strategy,
        int expectedOffset)
    {
        var identityHeader = new Header(
            SchemaIdentityHeaderNames.Value,
            SchemaIdentityFraming.CreateSchemaGuidFrame(s_schemaGuid));
        byte[] payload = [0, 0, 0, 0, 42, 7, 8];

        _ = SchemaIdentityFraming.Read(
            payload,
            identityHeader,
            strategy,
            out int payloadOffset,
            out _);

        await Assert.That(payloadOffset).IsEqualTo(expectedOffset);
    }

    [Test]
    public void ReadPrefix_UnknownMagicByte_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() => SchemaIdentityFraming.ReadPrefix([2, 0, 0, 0, 1], out _));
    }

    [Test]
    public void ReadPrefix_GuidFrame_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() => SchemaIdentityFraming.ReadPrefix(s_guidVector, out _));
    }

    [Test]
    public void ReadPrefix_NegativeId_ThrowsInvalidDataException()
    {
        Assert.Throws<InvalidDataException>(() =>
            SchemaIdentityFraming.ReadPrefix([0, 0xff, 0xff, 0xff, 0xff], out _));
    }

    [Test]
    public void ReadPrefix_TruncatedIdentity_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() => SchemaIdentityFraming.ReadPrefix([0, 0, 0, 1], out _));
    }

    [Test]
    public void ReadHeader_MissingHeader_ThrowsInvalidDataException()
    {
        Assert.Throws<InvalidDataException>(() =>
            SchemaIdentityFraming.Read(
                [0, 0, 0, 0, 42],
                identityHeader: null,
                SchemaIdDeserializerStrategy.Header,
                out _,
                out _));
    }

    [Test]
    public void ReadHeader_NullValue_ThrowsInvalidDataException()
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            var identityHeader = new Header(SchemaIdentityHeaderNames.Value, (byte[]?)null);
            _ = SchemaIdentityFraming.ReadHeader(in identityHeader, out _);
        });
    }

    [Test]
    public void ReadHeader_MalformedValue_ThrowsInvalidDataException()
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            var identityHeader = new Header(SchemaIdentityHeaderNames.Value, new byte[] { 1, 2, 3 });
            _ = SchemaIdentityFraming.ReadHeader(in identityHeader, out _);
        });
    }

    [Test]
    public void WriteSchemaId_NegativeId_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SchemaIdentityFraming.WriteSchemaId(new byte[5], -1));
    }

    [Test]
    public void SchemaIdentity_EmptyGuid_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => _ = new SchemaIdentity(Guid.Empty));
    }

    [Test]
    [Arguments(null, false, true, 0)]
    [Arguments(null, false, false, 1)]
    [Arguments(null, true, false, 2)]
    [Arguments(null, true, true, 2)]
    [Arguments(42, false, true, 3)]
    [Arguments(42, true, false, 3)]
    [Arguments(42, true, true, 3)]
    public async Task ResolveSelection_UsesDocumentedPrecedence(
        int? useSchemaId,
        bool useLatestVersion,
        bool autoRegisterSchemas,
        int expected)
    {
        SchemaSelectionMode actual = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            useSchemaId,
            useLatestVersion,
            autoRegisterSchemas);

        await Assert.That((int)actual).IsEqualTo(expected);
    }

    [Test]
    public void ResolveSelection_NegativeExplicitId_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
                useSchemaId: -1,
                useLatestVersion: false,
                autoRegisterSchemas: false));
    }

    private static SerializationContext CreateGuidHeaderContext(string topic, int schemaId)
    {
        var guid = new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        return new SerializationContext
        {
            Topic = topic,
            Component = SerializationComponent.Value,
            Headers = new Headers(1).Add(
                SchemaIdentityHeaderNames.Value,
                SchemaIdentityFraming.CreateSchemaGuidFrame(guid))
        };
    }

    private sealed class CapturingRuleExecutor : ISchemaRegistryRuleExecutor
    {
        internal Schema? Schema
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleContext context)
        {
            Schema = context.Schema;
            return payload;
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleContext context)
        {
            return payload;
        }
    }

    private sealed class FixedAsyncSubjectNameStrategy(string subject) : IAsyncSubjectNameStrategy
    {
        public ValueTask<string> GetSubjectNameAsync(
            string topic,
            string? recordType,
            bool isKey,
            CancellationToken cancellationToken = default)
        {
            return new(subject);
        }
    }
}
