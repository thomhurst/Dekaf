using System.Buffers;
using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Text;
using Avro.Generic;
using Avro.IO;
using Avro.Specific;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.Serialization;
using NSubstitute;
using AvroSchema = Avro.Schema;
using RegistrySchema = Dekaf.SchemaRegistry.Schema;

namespace Dekaf.Tests.Unit.SchemaRegistry;

// Tests that call Avro.Util.LogicalTypeFactory.Instance.Register mutate a process-global,
// non-thread-safe dictionary, so they share the "AvroLogicalTypeFactory" key.
public sealed class AvroSerializerTests
{
    private static readonly int[] s_customLogicalValueTypeValues = [1, 2];

    private const string SimpleRecordSchema = """
        {
            "type": "record",
            "name": "SimpleRecord",
            "namespace": "test",
            "fields": [
                { "name": "id", "type": "int" },
                { "name": "name", "type": "string" }
            ]
        }
        """;

    private const string SpecificScalarRecordSchema = """
        {
            "type": "record",
            "name": "SpecificScalarRecord",
            "namespace": "test",
            "fields": [
                { "name": "nothing", "type": "null" },
                { "name": "enabled", "type": "boolean" },
                { "name": "count", "type": "int" },
                { "name": "sequence", "type": "long" },
                { "name": "ratio", "type": "float" },
                { "name": "total", "type": "double" },
                { "name": "name", "type": "string" },
                { "name": "payload", "type": "bytes" }
            ]
        }
        """;

    private const string SpecificArrayRecordSchema = """
        {
            "type": "record",
            "name": "SpecificArrayRecord",
            "namespace": "test",
            "fields": [
                { "name": "values", "type": { "type": "array", "items": "int" } }
            ]
        }
        """;

    private const string SpecificMissingPropertySchema = """
        {
            "type": "record",
            "name": "SpecificMissingPropertyRecord",
            "namespace": "test",
            "fields": [{ "name": "missing", "type": "int" }]
        }
        """;

    private const string SpecificMismatchedPropertySchema = """
        {
            "type": "record",
            "name": "SpecificMismatchedPropertyRecord",
            "namespace": "test",
            "fields": [{ "name": "count", "type": "int" }]
        }
        """;

    private const string SpecificCaseInsensitivePropertySchema = """
        {
            "type": "record",
            "name": "SpecificCaseInsensitivePropertyRecord",
            "namespace": "test",
            "fields": [{ "name": "userId", "type": "int" }]
        }
        """;

    private const string SpecificVirtualPropertySchema = """
        {
            "type": "record",
            "name": "SpecificVirtualPropertyRecord",
            "namespace": "test",
            "fields": [{ "name": "count", "type": "int" }]
        }
        """;

    private const string SpecificAmbiguousPropertySchema = """
        {
            "type": "record",
            "name": "SpecificAmbiguousPropertyRecord",
            "namespace": "test",
            "fields": [{ "name": "count", "type": "int" }]
        }
        """;

    private const string SpecificAliasedPropertySchema = """
        {
            "type": "record",
            "name": "SpecificAliasedPropertyRecord",
            "namespace": "test",
            "fields": [
                { "name": "Name", "type": "string" },
                { "name": "name", "type": "string" }
            ]
        }
        """;

    internal const string SpecificMigrationRecordSchema = """
        {
            "type": "record",
            "name": "SpecificMigrationRecord",
            "namespace": "Dekaf.Tests.Unit.SchemaRegistry",
            "fields": [
                { "name": "name", "type": "string" },
                { "name": "age", "type": "int" }
            ]
        }
        """;

    private const string SpecificMigrationReorderedSchema = """
        {
            "type": "record",
            "name": "SpecificMigrationRecord",
            "namespace": "Dekaf.Tests.Unit.SchemaRegistry",
            "fields": [
                { "name": "age", "type": "int" },
                { "name": "name", "type": "string" }
            ]
        }
        """;

    private const string AllFieldTypesSchema = """
        {
            "type": "record",
            "name": "AllFieldTypes",
            "namespace": "test",
            "fields": [
                { "name": "nullValue", "type": "null" },
                { "name": "booleanValue", "type": "boolean" },
                { "name": "intValue", "type": "int" },
                { "name": "longValue", "type": "long" },
                { "name": "floatValue", "type": "float" },
                { "name": "doubleValue", "type": "double" },
                { "name": "bytesValue", "type": "bytes" },
                { "name": "stringValue", "type": "string" },
                { "name": "enumValue", "type": { "type": "enum", "name": "State", "symbols": ["ON", "OFF"] } },
                { "name": "fixedValue", "type": { "type": "fixed", "name": "Hash", "size": 4 } },
                { "name": "arrayValue", "type": { "type": "array", "items": "int" } },
                { "name": "mapValue", "type": { "type": "map", "values": "string" } },
                { "name": "unionValue", "type": ["null", "string"] },
                {
                    "name": "nestedValue",
                    "type": {
                        "type": "record",
                        "name": "Nested",
                        "fields": [{ "name": "value", "type": "long" }]
                    }
                }
            ]
        }
        """;

    private const string LogicalFieldTypesSchema = """
        {
            "type": "record",
            "name": "LogicalFieldTypes",
            "namespace": "test",
            "fields": [
                { "name": "dateValue", "type": { "type": "int", "logicalType": "date" } },
                { "name": "timeMillisValue", "type": { "type": "int", "logicalType": "time-millis" } },
                { "name": "timeMicrosValue", "type": { "type": "long", "logicalType": "time-micros" } },
                { "name": "timestampMillisValue", "type": { "type": "long", "logicalType": "timestamp-millis" } },
                { "name": "timestampMicrosValue", "type": { "type": "long", "logicalType": "timestamp-micros" } },
                { "name": "localTimestampMillisValue", "type": { "type": "long", "logicalType": "local-timestamp-millis" } },
                { "name": "localTimestampMicrosValue", "type": { "type": "long", "logicalType": "local-timestamp-micros" } },
                { "name": "uuidValue", "type": { "type": "string", "logicalType": "uuid" } },
                {
                    "name": "dateArrayValue",
                    "type": { "type": "array", "items": { "type": "int", "logicalType": "date" } }
                },
                {
                    "name": "decimalBytesValue",
                    "type": { "type": "bytes", "logicalType": "decimal", "precision": 8, "scale": 2 }
                },
                {
                    "name": "fixedSeedValue",
                    "type": { "type": "fixed", "name": "DecimalFixed", "size": 8 }
                },
                {
                    "name": "decimalFixedValue",
                    "type": {
                        "type": "DecimalFixed",
                        "logicalType": "decimal",
                        "precision": 16,
                        "scale": 2
                    }
                }
            ]
        }
        """;

    private const string IntListSchema = """
        {
            "type": "record",
            "name": "IntListRecord",
            "fields": [{ "name": "values", "type": { "type": "array", "items": "int" } }]
        }
        """;

    private const string NullableIntArraySchema = """
        {
            "type": "record",
            "name": "NullableIntArrayRecord",
            "fields": [{ "name": "values", "type": { "type": "array", "items": ["null", "int"] } }]
        }
        """;

    private const string NestedRecordListSchema = """
        {
            "type": "record",
            "name": "NestedRecordList",
            "fields": [{
                "name": "values",
                "type": {
                    "type": "array",
                    "items": {
                        "type": "record",
                        "name": "NestedListValue",
                        "fields": [{ "name": "id", "type": "int" }]
                    }
                }
            }]
        }
        """;

    private const string NullableNonIntArraySchema = """
        {
          "type": "record",
          "name": "NullableNonIntArrayRecord",
          "fields": [
            { "name": "values", "type": { "type": "array", "items": ["null", "string"] } }
          ]
        }
        """;

    private const string LocalTimestampSchema = """
        {
            "type": "record",
            "name": "LocalTimestampRecord",
            "fields": [{
                "name": "value",
                "type": { "type": "long", "logicalType": "local-timestamp-micros" }
            }]
        }
        """;

    private const string TinyDecimalSchema = """
        {
            "type": "record",
            "name": "TinyDecimalRecord",
            "fields": [
                { "name": "seed", "type": { "type": "fixed", "name": "TinyDecimal", "size": 1 } },
                {
                    "name": "value",
                    "type": {
                        "type": "TinyDecimal",
                        "logicalType": "decimal",
                        "precision": 2,
                        "scale": 0
                    }
                }
            ]
        }
        """;

    private static SerializationContext CreateContext(string topic = "test-topic", bool isKey = false)
    {
        return new()
        {
            Topic = topic,
            Component = isKey ? SerializationComponent.Key : SerializationComponent.Value
        };
    }

    private static byte[] SerializeAvroRecord(GenericRecord record, Avro.RecordSchema schema)
    {
        using var ms = new MemoryStream();
        var encoder = new BinaryEncoder(ms);
        var writer = new GenericDatumWriter<GenericRecord>(schema);
        writer.Write(record, encoder);
        encoder.Flush();
        return ms.ToArray();
    }

    private sealed class CapturingRuleExecutor(
        byte[]? serializedPayload = null,
        byte[]? deserializedPayload = null) : ISchemaRegistryRuleExecutor
    {
        public SchemaRegistryRuleContext? SerializeContext
        {
            get; private set;
        }
        public SchemaRegistryRuleContext? DeserializeContext
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleContext context)
        {
            SerializeContext = SchemaRegistryRuleContextSnapshot.Capture(context);
            return serializedPayload ?? payload;
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleContext context)
        {
            DeserializeContext = SchemaRegistryRuleContextSnapshot.Capture(context);
            return deserializedPayload ?? payload;
        }
    }

    [Test]
    public async Task Serializer_SerializesGenericRecord_WithWireFormat()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 42);
        record.Add("name", "test");

        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        // Act
        serializer.Serialize(record, ref buffer, context);

        // Assert
        ReadOnlyMemory<byte> data = buffer.WrittenMemory;

        // Verify wire format: [magic byte] [4-byte schema ID] [Avro payload]
        await Assert.That(data.Length).IsGreaterThan(5);
        await Assert.That(data.Span[0]).IsEqualTo((byte)0x00); // Magic byte

        int schemaId = BinaryPrimitives.ReadInt32BigEndian(data.Span.Slice(1, 4));
        await Assert.That(schemaId).IsGreaterThan(0);
    }

    [Test]
    public async Task HeaderStrategy_GenericRecord_WritesExactVectorAndRoundTrips()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            schemaRegistry,
            new AvroSerializerConfig
            {
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header,
                SubjectNameStrategy = SubjectNameStrategy.RecordName
            });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 42);
        record.Add("name", "test");
        var buffer = new ArrayBufferWriter<byte>();
        var headers = new Headers();
        var context = new SerializationContext
        {
            Topic = "avro-header",
            Component = SerializationComponent.Value,
            Headers = headers
        };

        serializer.Serialize(record, ref buffer, context);

        byte[] expectedPayload = SerializeAvroRecord(record, schema);
        byte[] expectedGuidFrame = SchemaIdentityFraming.CreateSchemaGuidFrame(
            new Guid(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(expectedPayload);
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo(SchemaIdentityHeaderNames.Value);
        await Assert.That(headers[0].Value.ToArray()).IsEquivalentTo(expectedGuidFrame);
        for (int index = 0; index < 32; index++)
        {
            headers.Add(new Header($"application-{index}", ReadOnlyMemory<byte>.Empty));
        }

        int lookupCountBeforeDeserialize = schemaRegistry.LookupSchemaCallCount;

        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            schemaRegistry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header
            });
        GenericRecord result = deserializer.Deserialize(buffer.WrittenMemory, context);
        await Assert.That(result["id"]).IsEqualTo(42);
        await Assert.That(result["name"].ToString()).IsEqualTo("test");
        await Assert.That(schemaRegistry.LastGetSchemaByGuidCancellationToken.CanBeCanceled).IsTrue();
        await Assert.That(schemaRegistry.LookupSchemaCallCount).IsEqualTo(lookupCountBeforeDeserialize);
    }

    [Test]
    public async Task HeaderStrategy_LookupMode_UsesRuntimeGenericRecordSchema()
    {
        const string Subject = "avro-lookup-value";
        const string WriterSchemaText =
            """
            {"type":"record","name":"LookupRecord","fields":[{"name":"id","type":"int"}]}
            """;
        const string LatestSchemaText =
            """
            {"type":"record","name":"LookupRecord","fields":[{"name":"id","type":"int"},{"name":"name","type":"string","default":""}]}
            """;
        using var schemaRegistry = new MockSchemaRegistryClient
        {
            LookupRequiresRuleSetPresenceMatch = true
        };
        int writerSchemaId = await schemaRegistry.RegisterSchemaAsync(
            Subject,
            new RegistrySchema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = WriterSchemaText,
                RuleSet = new SchemaRuleSet { DomainRules = [] }
            });
        _ = await schemaRegistry.RegisterSchemaAsync(
            Subject,
            new RegistrySchema { SchemaType = SchemaType.Avro, SchemaString = LatestSchemaText });
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            schemaRegistry,
            new AvroSerializerConfig
            {
                AutoRegisterSchemas = false,
                SchemaIdStrategy = SchemaIdSerializerStrategy.Header
            });
        var writerSchema = (Avro.RecordSchema)AvroSchema.Parse(WriterSchemaText);
        var record = new GenericRecord(writerSchema);
        record.Add("id", 42);
        var destination = new ArrayBufferWriter<byte>();
        var headers = new Headers();

        serializer.Serialize(record, ref destination, new SerializationContext
        {
            Topic = "avro-lookup",
            Component = SerializationComponent.Value,
            Headers = headers
        });

        byte[] expectedFrame = SchemaIdentityFraming.CreateSchemaGuidFrame(
            new Guid(writerSchemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        await Assert.That(headers.Single().Value.ToArray()).IsEquivalentTo(expectedFrame);
    }

    [Test]
    public async Task HeaderStrategy_InlineValidationCacheDistinguishesGuidSchemas()
    {
        const string RuleFreeSchemaText =
            "{\"type\":\"record\",\"name\":\"GuidValidationRecord\",\"fields\":[{\"name\":\"id\",\"type\":\"int\"}]}";
        const string RuledSchemaText =
            "{\"type\":\"record\",\"name\":\"GuidValidationRecord\",\"fields\":[{\"name\":\"id\",\"type\":\"int\",\"confluent:rules\":[{\"name\":\"positive\",\"expr\":\"this > 0\"}]}]}";
        using var registry = new MockSchemaRegistryClient();
        int ruleFreeId = await registry.RegisterSchemaAsync("guid-rule-free", new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = RuleFreeSchemaText
        });
        int ruledId = await registry.RegisterSchemaAsync("guid-ruled", new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = RuledSchemaText
        });
        var ruleFreeSchema = (Avro.RecordSchema)AvroSchema.Parse(RuleFreeSchemaText);
        var ruleFreeRecord = new GenericRecord(ruleFreeSchema);
        ruleFreeRecord.Add("id", -1);
        var ruledSchema = (Avro.RecordSchema)AvroSchema.Parse(RuledSchemaText);
        var ruledRecord = new GenericRecord(ruledSchema);
        ruledRecord.Add("id", -1);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });

        _ = deserializer.Deserialize(
            SerializeAvroRecord(ruleFreeRecord, ruleFreeSchema),
            CreateGuidContext(ruleFreeId));
        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            deserializer.Deserialize(
                SerializeAvroRecord(ruledRecord, ruledSchema),
                CreateGuidContext(ruledId)));

        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("positive");

        static SerializationContext CreateGuidContext(int schemaId)
        {
            return new()
            {
                Topic = "guid-validation",
                Component = SerializationComponent.Value,
                Headers = new Headers().Add(new Header(
                    SchemaIdentityHeaderNames.Value,
                    SchemaIdentityFraming.CreateSchemaGuidFrame(
                        new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))))
            };
        }
    }

    [Test]
    [Arguments(SchemaIdDeserializerStrategy.Header)]
    [Arguments(SchemaIdDeserializerStrategy.Dual)]
    public async Task GuidStrategy_ReferencedGenericRecord_ResolvesWriterReferences(
        SchemaIdDeserializerStrategy strategy)
    {
        const string AddressSchemaJson =
            """
            {"type":"record","name":"Address","namespace":"test","fields":[{"name":"city","type":"string"}]}
            """;
        const string RootSchemaJson =
            """
            {"type":"record","name":"ReferencedRoot","namespace":"test","fields":[{"name":"address","type":"test.Address"}]}
            """;
        using var schemaRegistry = new MockSchemaRegistryClient();
        _ = await schemaRegistry.RegisterSchemaAsync(
            "address-value",
            new RegistrySchema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = AddressSchemaJson
            });
        int rootSchemaId = await schemaRegistry.RegisterSchemaAsync(
            "avro-reference-value",
            new RegistrySchema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = RootSchemaJson,
                References =
                [
                    new SchemaReference
                    {
                        Name = "test.Address",
                        Subject = "address-value",
                        Version = 1
                    }
                ]
            });
        var names = new Avro.SchemaNames();
        var addressSchema = (Avro.RecordSchema)AvroSchema.Parse(AddressSchemaJson, names);
        var rootSchema = (Avro.RecordSchema)AvroSchema.Parse(RootSchemaJson, names);
        var address = new GenericRecord(addressSchema);
        address.Add("city", "London");
        var record = new GenericRecord(rootSchema);
        record.Add("address", address);
        var headers = new Headers
        {
            new(
                SchemaIdentityHeaderNames.Value,
                SchemaIdentityFraming.CreateSchemaGuidFrame(
                    new Guid(rootSchemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)))
        };
        var context = new SerializationContext
        {
            Topic = "avro-reference",
            Component = SerializationComponent.Value,
            Headers = headers
        };
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            schemaRegistry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = strategy
            });

        GenericRecord result = deserializer.Deserialize(SerializeAvroRecord(record, rootSchema), context);

        var resolvedAddress = (GenericRecord)result["address"];
        await Assert.That(resolvedAddress["city"].ToString()).IsEqualTo("London");
    }

    [Test]
    public async Task Serializer_DirectPath_RetainsPayloadSizeHighWaterMark()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var largeRecord = new GenericRecord(schema);
        largeRecord.Add("id", 1);
        largeRecord.Add("name", new string('x', 4096));
        var smallRecord = new GenericRecord(schema);
        smallRecord.Add("id", 2);
        smallRecord.Add("name", "small");
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        AvroSerializationThreadState? previousState = AvroCodecThreadStateCache.Serialization;
        int largePayloadHint;
        int smallPayloadHint;

        try
        {
            AvroCodecThreadStateCache.Serialization = new AvroSerializationThreadState();
            serializer.Serialize(largeRecord, ref buffer, context);
            largePayloadHint = AvroCodecThreadStateCache.Serialization.PayloadSizeHint;
            buffer.ResetWrittenCount();

            serializer.Serialize(smallRecord, ref buffer, context);
            smallPayloadHint = AvroCodecThreadStateCache.Serialization.PayloadSizeHint;
        }
        finally
        {
            AvroCodecThreadStateCache.Serialization = previousState;
        }

        await Assert.That(largePayloadHint).IsGreaterThan(1024);
        await Assert.That(smallPayloadHint).IsEqualTo(largePayloadHint);
    }

    [Test]
    public async Task Serializer_GenericRecord_AllFieldTypes_MatchesApacheAvroBytes()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(AllFieldTypesSchema);
        var record = new GenericRecord(schema);
        var nestedSchema = (Avro.RecordSchema)schema["nestedValue"].Schema;
        var nested = new GenericRecord(nestedSchema);
        nested.Add("value", 9_876_543_210L);

        record.Add("nullValue", null!);
        record.Add("booleanValue", true);
        record.Add("intValue", -123_456);
        record.Add("longValue", 9_876_543_210L);
        record.Add("floatValue", -123.25f);
        record.Add("doubleValue", Math.PI);
        record.Add("bytesValue", new byte[] { 0, 1, 127, 128, 255 });
        record.Add("stringValue", string.Concat(Enumerable.Repeat("Grüße 🌍 ", 40)));
        record.Add("enumValue", new GenericEnum((Avro.EnumSchema)schema["enumValue"].Schema, "OFF"));
        record.Add("fixedValue", new GenericFixed((Avro.FixedSchema)schema["fixedValue"].Schema, [1, 2, 3, 4]));
        record.Add("arrayValue", new[] { int.MinValue, -1, 0, 1, int.MaxValue });
        record.Add("mapValue", new Dictionary<string, object>
        {
            ["first"] = "alpha",
            ["second"] = "βeta"
        });
        record.Add("unionValue", "selected");
        record.Add("nestedValue", nested);

        await AssertSerializedPayloadMatchesApache(serializer, schema, record);
    }

    [Test]
    public async Task Serializer_GenericRecord_NonDictionaryMap_IsRejected()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            """{"type":"record","name":"MapRecord","fields":[{"name":"mapValue","type":{"type":"map","values":"string"}}]}""");
        var record = new GenericRecord(schema);
        record.Add("mapValue", new SortedDictionary<string, object>());
        var buffer = new ArrayBufferWriter<byte>();

        Assert.Throws<Avro.AvroTypeException>(
            () => serializer.Serialize(record, ref buffer, CreateContext()));
    }

    [Test]
    public async Task Serializer_GenericRecord_LogicalFieldTypes_MatchesApacheAvroBytes()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(LogicalFieldTypesSchema);
        var record = new GenericRecord(schema);
        DateTime timestamp = new DateTime(2026, 8, 16, 14, 23, 45, 678, DateTimeKind.Utc).AddTicks(9_010);

        record.Add("dateValue", new DateTime(2026, 8, 16, 0, 0, 0, DateTimeKind.Utc));
        record.Add("timeMillisValue", new TimeSpan(0, 14, 23, 45, 678));
        record.Add("timeMicrosValue", new TimeSpan(0, 14, 23, 45, 678).Add(TimeSpan.FromTicks(9_010)));
        record.Add("timestampMillisValue", timestamp);
        record.Add("timestampMicrosValue", timestamp);
        record.Add("localTimestampMillisValue", timestamp);
        record.Add("localTimestampMicrosValue", timestamp);
        record.Add("uuidValue", Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        record.Add("dateArrayValue", new[]
        {
            new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 8, 16, 0, 0, 0, DateTimeKind.Utc)
        });
        record.Add("decimalBytesValue", new Avro.AvroDecimal(new BigInteger(-12_345), 2));
        record.Add(
            "fixedSeedValue",
            new GenericFixed((Avro.FixedSchema)schema["fixedSeedValue"].Schema, new byte[8]));
        record.Add("decimalFixedValue", new Avro.AvroDecimal(new BigInteger(98_765), 2));

        await AssertSerializedPayloadMatchesApache(serializer, schema, record);
    }

    [Test]
    public async Task Serializer_GenericRecord_LogicalUnion_UsesFirstCompatibleBranch()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            """
            {
                "type": "record",
                "name": "LogicalUnionRecord",
                "fields": [{
                    "name": "value",
                    "type": [
                        { "type": "int", "logicalType": "date" },
                        { "type": "long", "logicalType": "timestamp-millis" }
                    ]
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("value", new DateTime(2026, 8, 16, 0, 0, 0, DateTimeKind.Utc));

        await AssertSerializedPayloadMatchesApache(serializer, schema, record);
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_SelectedCustomLogicalBranch_IsRejected()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new StringBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomLogicalUnionRecord",
                "fields": [{
                    "name": "value",
                    "type": [
                        { "type": "bytes", "logicalType": "{{StringBytesLogicalType.LogicalName}}" },
                        "string"
                    ]
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("value", "logical-value");

        await Assert.That(SerializeLogical).Throws<Avro.AvroTypeException>();

        var primitiveRecord = new GenericRecord(schema);
        primitiveRecord.Add("value", "primitive-value");
        await AssertSerializedPayloadMatchesApache(serializer, schema, primitiveRecord);

        void SerializeLogical()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_SelectedMultipleCustomLogicalBranches_AreRejected()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new StringBytesLogicalType());
        Avro.Util.LogicalTypeFactory.Instance.Register(new StringTextLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "MultipleCustomLogicalUnionRecord",
                "fields": [{
                    "name": "value",
                    "type": [
                        { "type": "bytes", "logicalType": "{{StringBytesLogicalType.LogicalName}}" },
                        { "type": "string", "logicalType": "{{StringTextLogicalType.LogicalName}}" }
                    ]
                }]
            }
            """);
        var bytesRecord = new GenericRecord(schema);
        bytesRecord.Add("value", "logical-bytes");
        var textRecord = new GenericRecord(schema);
        textRecord.Add("value", "text-value");

        await Assert.That(() => Serialize(bytesRecord)).Throws<Avro.AvroTypeException>();
        await Assert.That(() => Serialize(textRecord)).Throws<Avro.AvroTypeException>();

        void Serialize(GenericRecord record)
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_CustomLogicalValueTypeUnionArray_IsRejected()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new IntBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomLogicalValueTypeArrayRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            { "type": "bytes", "logicalType": "{{IntBytesLogicalType.LogicalName}}" },
                            "int"
                        ]
                    }
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("values", s_customLogicalValueTypeValues);

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_CustomLogicalValueTypeList_IsRejected(int collectionKind)
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new IntBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomLogicalValueTypeListRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": { "type": "bytes", "logicalType": "{{IntBytesLogicalType.LogicalName}}" }
                    }
                }]
            }
            """);
        object values = collectionKind switch
        {
            0 => new List<int> { 1, 2 },
            1 => new Collection<int>([1, 2]),
            2 => new NonGenericIntValues(),
            _ => throw new ArgumentOutOfRangeException(nameof(collectionKind))
        };
        var record = new GenericRecord(schema);
        record.Add("values", values);

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_CustomLogicalUnionNonGenericValueTypeList_IsRejected()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new IntBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomLogicalUnionNonGenericValueTypeListRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            { "type": "bytes", "logicalType": "{{IntBytesLogicalType.LogicalName}}" },
                            "string"
                        ]
                    }
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("values", new NonGenericIntValues());

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_CustomStructUnionList_IsRejectedBeforeIndexing()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new CustomStructBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomStructUnionListRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            { "type": "bytes", "logicalType": "{{CustomStructBytesLogicalType.LogicalName}}" },
                            "string"
                        ]
                    }
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("values", new Collection<CustomLogicalValue>([new(1)]));

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_CustomStructInterfaceUnionList_IsRejectedBeforeIndexing()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new CustomStructInterfaceBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomStructInterfaceUnionListRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            { "type": "bytes", "logicalType": "{{CustomStructInterfaceBytesLogicalType.LogicalName}}" },
                            "string"
                        ]
                    }
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("values", new ThrowingNonGenericIndexerValues());

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(0, true)]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_CustomStructUnionReferenceList_Serializes(
        int collectionKind,
        bool includeValue)
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new CustomStructBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomStructUnionReferenceListRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            { "type": "bytes", "logicalType": "{{CustomStructBytesLogicalType.LogicalName}}" },
                            "string"
                        ]
                    }
                }]
            }
            """);
        System.Collections.IList values = collectionKind switch
        {
            0 => includeValue ? new List<string> { "value" } : new List<string>(),
            1 => includeValue ? new System.Collections.ArrayList { "value" } : [],
            _ => throw new ArgumentOutOfRangeException(nameof(collectionKind))
        };
        var record = new GenericRecord(schema);
        record.Add("values", values);
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", includeValue ? new object[] { "value" } : []);

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_CustomStructUnionGenericRecordList_Serializes()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new CustomStructBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomStructUnionGenericRecordListRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            { "type": "bytes", "logicalType": "{{CustomStructBytesLogicalType.LogicalName}}" },
                            { "type": "record", "name": "Nested", "fields": [{ "name": "id", "type": "int" }] }
                        ]
                    }
                }]
            }
            """);
        var nestedSchema = (Avro.RecordSchema)((Avro.UnionSchema)((Avro.ArraySchema)schema.Fields[0].Schema).ItemSchema)[1];
        var nested = new GenericRecord(nestedSchema);
        nested.Add("id", 42);
        var record = new GenericRecord(schema);
        record.Add("values", new List<GenericRecord> { nested });
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", new object[] { nested });

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(0, true)]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(2, false)]
    [Arguments(2, true)]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_ConditionalNullableUnionCollection_AcceptsEmptyOrNulls(
        int collectionKind,
        bool includeNull)
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new IntBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "ConditionalNullableUnionCollectionRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            "null",
                            { "type": "bytes", "logicalType": "{{IntBytesLogicalType.LogicalName}}" }
                        ]
                    }
                }]
            }
            """);
        int?[] nullableValues = includeNull ? new int?[] { null } : [];
        object values = collectionKind switch
        {
            0 => nullableValues,
            1 => new List<int?>(nullableValues),
            2 => new Collection<int?>(nullableValues),
            _ => throw new ArgumentOutOfRangeException(nameof(collectionKind))
        };
        var record = new GenericRecord(schema);
        record.Add("values", values);
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", includeNull ? new object?[] { null } : []);

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_AssignableCustomLogicalBranches_AreRejected(
        bool arrayFirst)
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new IntListBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        string branches = arrayFirst
            ? $$"""{ "type": "array", "items": "int" }, { "type": "bytes", "logicalType": "{{IntListBytesLogicalType.LogicalName}}" }"""
            : $$"""{ "type": "bytes", "logicalType": "{{IntListBytesLogicalType.LogicalName}}" }, { "type": "array", "items": "int" }""";
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "CustomLogicalStructuralUnionRecord",
                "fields": [{ "name": "value", "type": [{{branches}}] }]
            }
            """);
        var record = new GenericRecord(schema);
        int[] values = arrayFirst ? new[] { -1, 2 } : new[] { 1, 2 };
        record.Add("value", new List<int>(values));

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_SelectedAssignableCustomLogicalBranch_IsRejected()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new IntListBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "AssignableCustomLogicalUnionRecord",
                "fields": [{
                    "name": "value",
                    "type": [
                        { "type": "bytes", "logicalType": "{{IntListBytesLogicalType.LogicalName}}" },
                        { "type": "array", "items": "int" }
                    ]
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("value", new List<int> { -1, 2 });

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_AssignableLogicalValueTypeArray_IsRejected()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new ComparableBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "AssignableLogicalValueTypeArrayRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            { "type": "bytes", "logicalType": "{{ComparableBytesLogicalType.LogicalName}}" },
                            "int"
                        ]
                    }
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("values", s_customLogicalValueTypeValues);

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_AssignableLogicalReferenceCollection_IsRejected(
        bool useList,
        bool empty)
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new ComparableBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "AssignableLogicalReferenceCollectionRecord",
                "fields": [{
                    "name": "values",
                    "type": {
                        "type": "array",
                        "items": [
                            { "type": "bytes", "logicalType": "{{ComparableBytesLogicalType.LogicalName}}" },
                            "string"
                        ]
                    }
                }]
            }
            """);
        string[] values = empty ? [] : new[] { "plain-value" };
        var record = new GenericRecord(schema);
        record.Add("values", useList ? new List<string>(values) : values);

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [Arguments(false, "plain-value")]
    [Arguments(false, "logical-value")]
    [Arguments(true, "logical-value")]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_AssignableLogicalAndPrimitiveBranches_AreRejected(
        bool stringFirst,
        string value)
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new ComparableBytesLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        string logicalBranch = $$"""{ "type": "bytes", "logicalType": "{{ComparableBytesLogicalType.LogicalName}}" }""";
        string branches = stringFirst ? $"\"string\", {logicalBranch}" : $"{logicalBranch}, \"string\"";
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "AssignableLogicalPrimitiveUnionRecord",
                "fields": [{ "name": "value", "type": [{{branches}}] }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("value", value);

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    [NotInParallel("AvroLogicalTypeFactory")]
    public async Task Serializer_GenericRecord_SelectedExactAndAssignableLogicalBranch_IsRejected()
    {
        Avro.Util.LogicalTypeFactory.Instance.Register(new IntListBytesLogicalType());
        Avro.Util.LogicalTypeFactory.Instance.Register(new IntListStringLogicalType());
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "ExactAndAssignableLogicalUnionRecord",
                "fields": [{
                    "name": "value",
                    "type": [
                        { "type": "bytes", "logicalType": "{{IntListBytesLogicalType.LogicalName}}" },
                        { "type": "string", "logicalType": "{{IntListStringLogicalType.LogicalName}}" }
                    ]
                }]
            }
            """);
        var record = new GenericRecord(schema);
        record.Add("value", new List<int> { -1, 2 });

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    public async Task Serializer_GenericRecord_ListArray_MatchesApacheAvroBytes()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(IntListSchema);
        var record = new GenericRecord(schema);
        record.Add("values", new List<int> { int.MinValue, -1, 0, 1, int.MaxValue });
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", new[] { int.MinValue, -1, 0, 1, int.MaxValue });

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Serializer_GenericRecord_NullableUnionCollection_MatchesApacheAvroBytes(bool useList)
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(NullableIntArraySchema);
        var record = new GenericRecord(schema);
        record.Add("values", useList
            ? new List<int?> { int.MinValue, null, 0, int.MaxValue }
            : new int?[] { int.MinValue, null, 0, int.MaxValue });
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", new int?[] { int.MinValue, null, 0, int.MaxValue });

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    public async Task Serializer_GenericRecord_NullableUnionCollectionIList_MatchesApacheAvroBytes()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(NullableIntArraySchema);
        var record = new GenericRecord(schema);
        record.Add(
            "values",
            new Collection<int?>([int.MinValue, null, 0, int.MaxValue]));
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", new int?[] { int.MinValue, null, 0, int.MaxValue });

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    [Arguments("string", 0)]
    [Arguments("string", 1)]
    [Arguments("string", 2)]
    [Arguments("bytes", 0)]
    [Arguments("bytes", 1)]
    [Arguments("bytes", 2)]
    public async Task Serializer_GenericRecord_NullInNonNullableReferenceCollection_IsRejected(
        string itemType,
        int collectionKind)
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(
            $$"""
            {
                "type": "record",
                "name": "NonNullableReferenceArray",
                "fields": [{ "name": "values", "type": { "type": "array", "items": "{{itemType}}" } }]
            }
            """);
        object values = (itemType, collectionKind) switch
        {
            ("string", 0) => new string?[] { "first", null, "second" },
            ("string", 1) => new List<string?> { "first", null, "second" },
            ("string", 2) => new Collection<string?>(["first", null, "second"]),
            ("bytes", 0) => new byte[]?[] { new byte[] { 1 }, null, new byte[] { 2 } },
            ("bytes", 1) => new List<byte[]?> { new byte[] { 1 }, null, new byte[] { 2 } },
            ("bytes", 2) => new Collection<byte[]?>(
                new byte[]?[] { new byte[] { 1 }, null, new byte[] { 2 } }),
            _ => throw new ArgumentOutOfRangeException(nameof(collectionKind))
        };
        var record = new GenericRecord(schema);
        record.Add("values", values);

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    public async Task Serializer_GenericRecord_NestedRecordList_MatchesApacheAvroBytes()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(NestedRecordListSchema);
        var itemSchema = (Avro.RecordSchema)((Avro.ArraySchema)schema.Fields[0].Schema).ItemSchema;
        var first = new GenericRecord(itemSchema);
        first.Add("id", 1);
        var second = new GenericRecord(itemSchema);
        second.Add("id", 2);
        var record = new GenericRecord(schema);
        record.Add("values", new List<GenericRecord> { first, second });
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", new[] { first, second });

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(0, true)]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(2, false)]
    [Arguments(2, true)]
    public async Task Serializer_GenericRecord_NullableUnionWithoutValueBranch_AcceptsEmptyOrNulls(
        int collectionKind,
        bool includeNull)
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(NullableNonIntArraySchema);
        int?[] nullableValues = includeNull ? new int?[] { null } : [];
        object values = collectionKind switch
        {
            0 => nullableValues,
            1 => new List<int?>(nullableValues),
            2 => new Collection<int?>(nullableValues),
            _ => throw new ArgumentOutOfRangeException(nameof(collectionKind))
        };
        var record = new GenericRecord(schema);
        record.Add("values", values);
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", includeNull ? new object?[] { null } : []);

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Serializer_GenericRecord_NonNullableUnionWithoutValueBranch_AcceptsEmpty(
        int collectionKind)
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(NullableNonIntArraySchema);
        object values = collectionKind switch
        {
            0 => Array.Empty<int>(),
            1 => new List<int>(),
            2 => new Collection<int>(),
            _ => throw new ArgumentOutOfRangeException(nameof(collectionKind))
        };
        var record = new GenericRecord(schema);
        record.Add("values", values);
        var expectedRecord = new GenericRecord(schema);
        expectedRecord.Add("values", Array.Empty<object>());

        await AssertSerializedPayloadMatches(serializer, schema, record, expectedRecord);
    }

    [Test]
    public async Task Serializer_GenericRecord_LocalTimestamp_PreservesWallClock()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(LocalTimestampSchema);
        DateTime value = new DateTime(2026, 8, 16, 14, 23, 45, 678, DateTimeKind.Local).AddTicks(9_010);
        var record = new GenericRecord(schema);
        record.Add("value", value);
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(record, ref buffer, CreateContext());

        using var payload = new MemoryStream(buffer.WrittenSpan.Slice(5).ToArray());
        var decoder = new BinaryDecoder(payload);
        long expected = (DateTime.SpecifyKind(value, DateTimeKind.Unspecified) -
                        new DateTime(1970, 1, 1)).Ticks / 10;
        await Assert.That(decoder.ReadLong()).IsEqualTo(expected);
    }

    [Test]
    [Arguments(128)]
    [Arguments(-129)]
    public async Task Serializer_GenericRecord_FixedDecimalOverflow_IsRejected(int unscaledValue)
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        var schema = (Avro.RecordSchema)AvroSchema.Parse(TinyDecimalSchema);
        var record = new GenericRecord(schema);
        record.Add("seed", new GenericFixed((Avro.FixedSchema)schema["seed"].Schema, [0]));
        record.Add("value", new Avro.AvroDecimal(new BigInteger(unscaledValue), 0));

        await Assert.That(Serialize).Throws<ArgumentOutOfRangeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    public async Task Serializer_RuleExecutor_TransformsAvroPayload()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 42);
        record.Add("name", "plain");

        var replacement = new GenericRecord(schema!);
        replacement.Add("id", 99);
        replacement.Add("name", "encrypted");
        byte[] replacementPayload = SerializeAvroRecord(replacement, schema!);
        var executor = new CapturingRuleExecutor(serializedPayload: replacementPayload);
        var config = new AvroSerializerConfig { RuleExecutor = executor };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, CreateContext());

        await Assert.That(buffer.WrittenSpan.Slice(5).ToArray()).IsEquivalentTo(replacementPayload);
        await Assert.That(executor.SerializeContext).IsNotNull();
        await Assert.That(executor.SerializeContext!.PayloadFormat).IsEqualTo(SchemaRegistryPayloadFormat.Avro);
        await Assert.That(executor.SerializeContext.Subject).IsEqualTo("test-topic-value");
        await Assert.That(executor.SerializeContext.SchemaId).IsGreaterThan(0);
        await Assert.That(executor.SerializeContext.Schema).IsNotNull();
        await Assert.That(executor.SerializeContext.Schema!.SchemaType).IsEqualTo(SchemaType.Avro);
        await Assert.That(executor.SerializeContext.Schema.SchemaString).IsEqualTo(schema!.ToString());
        await Assert.That(schemaRegistry.GetSchemaCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task Deserializer_DeserializesGenericRecord_FromWireFormat()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();

        // Pre-register schema
        var schemaObj = new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        int schemaId = await schemaRegistry.RegisterSchemaAsync("test-topic-value", schemaObj);

        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);

        // Warm up the deserializer cache with the schema
        await deserializer.WarmupAsync(schemaId);

        // Serialize a record using the Avro library for correct binary encoding
        var avroSchema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(avroSchema!);
        record.Add("id", 42);
        record.Add("name", "test");
        byte[] avroPayload = SerializeAvroRecord(record, avroSchema!);

        // Create wire format
        byte[] wireFormat = new byte[1 + 4 + avroPayload.Length];
        wireFormat[0] = 0x00; // Magic byte
        BinaryPrimitives.WriteInt32BigEndian(wireFormat.AsSpan(1, 4), schemaId);
        avroPayload.CopyTo(wireFormat.AsSpan(5));

        SerializationContext context = CreateContext();

        // Act
        GenericRecord result = deserializer.Deserialize(wireFormat, context);

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That((int)result["id"]!).IsEqualTo(42);
        await Assert.That((string)result["name"]!).IsEqualTo("test");
    }

    [Test]
    public async Task Deserializer_DeserializesGenericRecord_FromSlicedWireMemory()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var schemaObj = new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        int schemaId = await schemaRegistry.RegisterSchemaAsync("test-topic-value", schemaObj);

        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);
        await deserializer.WarmupAsync(schemaId);

        var avroSchema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(avroSchema!);
        record.Add("id", 64);
        record.Add("name", "offset");

        byte[] wireFormat = CreateWireFormat(schemaId, SerializeAvroRecord(record, avroSchema!));
        int offset = 7;
        byte[] backing = new byte[offset + wireFormat.Length + 3];
        wireFormat.CopyTo(backing.AsSpan(offset));

        GenericRecord result = deserializer.Deserialize(backing.AsMemory(offset, wireFormat.Length), CreateContext());

        await Assert.That((int)result["id"]!).IsEqualTo(64);
        await Assert.That((string)result["name"]!).IsEqualTo("offset");
    }

    [Test]
    public async Task Deserializer_RuleExecutor_TransformsAvroPayload()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var schemaObj = new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        int schemaId = await schemaRegistry.RegisterSchemaAsync("test-topic-test.SimpleRecord", schemaObj);

        var avroSchema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var replacement = new GenericRecord(avroSchema!);
        replacement.Add("id", 7);
        replacement.Add("name", "plain");
        byte[] replacementPayload = SerializeAvroRecord(replacement, avroSchema!);
        byte[] wireFormat = CreateWireFormat(schemaId, "encrypted"u8.ToArray());
        var executor = new CapturingRuleExecutor(deserializedPayload: replacementPayload);
        var config = new AvroDeserializerConfig
        {
            SubjectNameStrategy = SubjectNameStrategy.TopicRecordName,
            RuleExecutor = executor
        };
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry, config);

        GenericRecord result = deserializer.Deserialize(wireFormat, CreateContext());

        await Assert.That((int)result["id"]!).IsEqualTo(7);
        await Assert.That((string)result["name"]!).IsEqualTo("plain");
        await Assert.That(executor.DeserializeContext).IsNotNull();
        await Assert.That(executor.DeserializeContext!.PayloadFormat).IsEqualTo(SchemaRegistryPayloadFormat.Avro);
        await Assert.That(executor.DeserializeContext.Subject).IsEqualTo("test-topic-test.SimpleRecord");
        await Assert.That(executor.DeserializeContext.SchemaId).IsEqualTo(schemaId);
        await Assert.That(executor.DeserializeContext.Schema).IsSameReferenceAs(schemaObj);
    }

    [Test]
    public async Task Serializer_RoundTrips_GenericRecord()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 123);
        record.Add("name", "round trip test");

        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        // Act
        serializer.Serialize(record, ref buffer, context);
        GenericRecord result = deserializer.Deserialize(buffer.WrittenMemory, context);

        // Assert
        await Assert.That((int)result["id"]!).IsEqualTo(123);
        await Assert.That((string)result["name"]!).IsEqualTo("round trip test");
    }

    [Test]
    public async Task Serializer_RoundTrips_GenericRecord_LargerThanInitialBuffer()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        string name = new string('x', 5000);
        record.Add("id", 321);
        record.Add("name", name);

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, CreateContext());

        GenericRecord result = deserializer.Deserialize(buffer.WrittenMemory, CreateContext());

        await Assert.That((int)result["id"]!).IsEqualTo(321);
        await Assert.That((string)result["name"]!).IsEqualTo(name);
    }

    [Test]
    public async Task Serializer_CachesSchemaId_ForSameSubject()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record1 = new GenericRecord(schema!);
        record1.Add("id", 1);
        record1.Add("name", "first");

        var record2 = new GenericRecord(schema!);
        record2.Add("id", 2);
        record2.Add("name", "second");

        var buffer1 = new ArrayBufferWriter<byte>();
        var buffer2 = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        // Act
        serializer.Serialize(record1, ref buffer1, context);
        serializer.Serialize(record2, ref buffer2, context);

        // Assert - both should have same schema ID
        int schemaId1 = BinaryPrimitives.ReadInt32BigEndian(buffer1.WrittenSpan.Slice(1, 4));
        int schemaId2 = BinaryPrimitives.ReadInt32BigEndian(buffer2.WrittenSpan.Slice(1, 4));
        await Assert.That(schemaId1).IsEqualTo(schemaId2);
    }

    [Test]
    public async Task Serializer_NormalizeSchemas_PassesNormalizeToRegistry()
    {
        ISchemaRegistryClient schemaRegistry = Substitute.For<ISchemaRegistryClient>();
        schemaRegistry.GetOrRegisterSchemaAsync(
                Arg.Any<string>(),
                Arg.Any<RegistrySchema>(),
                true,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(123));
        var config = new AvroSerializerConfig { NormalizeSchemas = true };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry, config);
        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "normalized");

        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, CreateContext());

        await schemaRegistry.Received(1).GetOrRegisterSchemaAsync(
            Arg.Any<string>(),
            Arg.Any<RegistrySchema>(),
            true,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Serializer_CachesGenericDatumWriter_ForSameSchema()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record1 = new GenericRecord(schema!);
        record1.Add("id", 1);
        record1.Add("name", "first");

        var record2 = new GenericRecord(schema!);
        record2.Add("id", 2);
        record2.Add("name", "second");

        var buffer1 = new ArrayBufferWriter<byte>();
        var buffer2 = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(record1, ref buffer1, context);
        serializer.Serialize(record2, ref buffer2, context);

        await Assert.That(serializer.CachedGenericWriterCount).IsEqualTo(1);
        await Assert.That(serializer.CachedSpecificWriterCount).IsEqualTo(0);
    }

    [Test]
    public async Task Serializer_SpecificRecord_ScalarFieldsMatchApacheAvroBytes()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<SpecificScalarRecord>(schemaRegistry);
        var record = new SpecificScalarRecord
        {
            Enabled = true,
            Count = -42,
            Sequence = long.MaxValue,
            Ratio = 1.25f,
            Total = -123.5,
            Name = "specific",
            Payload = [0, 1, 127, 255]
        };
        byte[] expected = SerializeSpecificAvroRecord(record);
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(record, ref buffer, CreateContext());

        await Assert.That(buffer.WrittenSpan.Slice(5).SequenceEqual(expected)).IsTrue();
        await Assert.That(serializer.CachedSpecificWriterCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Serializer_SpecificRecord_NonNullableReferenceFieldRejectsNull(bool nullBytes)
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<SpecificScalarRecord>(schemaRegistry);
        var record = new SpecificScalarRecord
        {
            Name = nullBytes ? "specific" : null!,
            Payload = nullBytes ? null! : []
        };

        await Assert.That(Serialize).Throws<Avro.AvroTypeException>();

        void Serialize()
        {
            var buffer = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref buffer, CreateContext());
        }
    }

    [Test]
    public async Task Serializer_InterfaceTypedSpecificRecord_FailsDuringPreparation()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();

        NotSupportedException exception = Assert.Throws<NotSupportedException>(
            () => GC.KeepAlive(new AvroSchemaRegistrySerializer<ISpecificRecord>(schemaRegistry)));

        await Assert.That(exception!.Message).Contains("trimming-unsafe runtime type discovery");
    }

    [Test]
    public async Task Serializer_SpecificRecord_UnsupportedFieldFailsDuringPreparation()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();

        NotSupportedException exception = Assert.Throws<NotSupportedException>(
            () => GC.KeepAlive(new AvroSchemaRegistrySerializer<SpecificArrayRecord>(schemaRegistry)));

        await Assert.That(exception!.Message).Contains("schema type Array is not supported");
    }

    [Test]
    public async Task Serializer_SpecificRecord_MissingPropertyFailsDuringPreparation()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();

        NotSupportedException exception = Assert.Throws<NotSupportedException>(
            () => GC.KeepAlive(new AvroSchemaRegistrySerializer<SpecificMissingPropertyRecord>(schemaRegistry)));

        await Assert.That(exception!.Message).Contains("a readable public property named 'missing' was not found");
    }

    [Test]
    public async Task Serializer_SpecificRecord_MismatchedPropertyTypeFailsDuringPreparation()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();

        NotSupportedException exception = Assert.Throws<NotSupportedException>(
            () => GC.KeepAlive(new AvroSchemaRegistrySerializer<SpecificMismatchedPropertyRecord>(schemaRegistry)));

        await Assert.That(exception!.Message).Contains("has type System.Int64, expected System.Int32");
    }

    [Test]
    public async Task Serializer_SpecificRecord_CaseInsensitivePropertyMatchesSchemaField()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<SpecificCaseInsensitivePropertyRecord>(schemaRegistry);
        var record = new SpecificCaseInsensitivePropertyRecord { UserId = 7 };
        byte[] expected = SerializeSpecificAvroRecord(record);
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(record, ref buffer, CreateContext());

        await Assert.That(buffer.WrittenSpan.Slice(5).SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task Serializer_SpecificRecord_OverridablePropertyFailsDuringPreparation()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        GC.KeepAlive(new SpecificVirtualPropertyDerivedRecord());

        NotSupportedException exception = Assert.Throws<NotSupportedException>(
            () => GC.KeepAlive(new AvroSchemaRegistrySerializer<SpecificVirtualPropertyRecord>(schemaRegistry)));

        await Assert.That(exception!.Message).Contains("property 'Count' has an overridable getter");
    }

    [Test]
    public async Task Serializer_SpecificRecord_AmbiguousPropertyFailsDuringPreparation()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();

        NotSupportedException exception = Assert.Throws<NotSupportedException>(
            () => GC.KeepAlive(new AvroSchemaRegistrySerializer<SpecificAmbiguousPropertyRecord>(schemaRegistry)));

        await Assert.That(exception!.Message).Contains("multiple public properties match 'count' ignoring case");
    }

    [Test]
    public async Task Serializer_SpecificRecord_PropertyCannotMatchMultipleSchemaFields()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();

        NotSupportedException exception = Assert.Throws<NotSupportedException>(
            () => GC.KeepAlive(new AvroSchemaRegistrySerializer<SpecificAliasedPropertyRecord>(schemaRegistry)));

        await Assert.That(exception!.Message).Contains("property 'Name' also matches another schema field");
    }

    [Test]
    public async Task Serializer_UsesTopicNameStrategy_ByDefault()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "test");

        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext("my-topic");

        // Act
        serializer.Serialize(record, ref buffer, context);

        // Assert - schema should be registered under "my-topic-value"
        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("my-topic-value");
    }

    [Test]
    public async Task Serializer_UsesKeySubject_ForKeyComponent()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "test");

        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext("my-topic", isKey: true);

        // Act
        serializer.Serialize(record, ref buffer, context);

        // Assert - schema should be registered under "my-topic-key"
        IReadOnlyList<string> subjects = await schemaRegistry.GetAllSubjectsAsync();
        await Assert.That(subjects).Contains("my-topic-key");
    }

    [Test]
    public async Task Deserializer_ThrowsOnInvalidMagicByte()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);

        byte[] invalidData = new byte[] { 0x01, 0x00, 0x00, 0x00, 0x01, 0x00 }; // Wrong magic byte
        SerializationContext context = CreateContext();

        // Act & Assert
        await Assert.That(() => deserializer.Deserialize(invalidData, context))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("magic byte");
    }

    [Test]
    public async Task Deserializer_ThrowsOnTooShortData()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);

        byte[] shortData = new byte[] { 0x00, 0x01, 0x02 }; // Less than 5 bytes
        SerializationContext context = CreateContext();

        // Act & Assert
        await Assert.That(() => deserializer.Deserialize(shortData, context))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("too short");
    }

    [Test]
    public async Task Config_AutoRegisterSchemas_DefaultsToTrue()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.AutoRegisterSchemas).IsTrue();
    }

    [Test]
    public async Task Config_SubjectNameStrategy_DefaultsToTopicName()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.SubjectNameStrategy).IsEqualTo(SubjectNameStrategy.TopicName);
    }

    [Test]
    public async Task Config_UseLatestVersion_DefaultsToFalse()
    {
        var config = new AvroSerializerConfig();
        await Assert.That(config.UseLatestVersion).IsFalse();
    }

    [Test]
    public async Task Config_SchemaIdentity_DefaultsMatchConfluent()
    {
        var serializerConfig = new AvroSerializerConfig();
        var deserializerConfig = new AvroDeserializerConfig();

        await Assert.That(serializerConfig.UseSchemaId).IsNull();
        await Assert.That(serializerConfig.SchemaIdStrategy).IsEqualTo(SchemaIdSerializerStrategy.Prefix);
        await Assert.That(deserializerConfig.SchemaIdStrategy).IsEqualTo(SchemaIdDeserializerStrategy.Dual);
    }

    [Test]
    public void Serializer_NegativeUseSchemaId_Throws()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
                schemaRegistry,
                new AvroSerializerConfig { UseSchemaId = -1 });
            GC.KeepAlive(serializer);
        });
    }

    [Test]
    public async Task Serializer_UseSchemaId_TakesPrecedenceOverLatestAndRegistration()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        var registrySchema = new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        int explicitId = await schemaRegistry.RegisterSchemaAsync("explicit-value", registrySchema);
        _ = await schemaRegistry.RegisterSchemaAsync("explicit-value", registrySchema);

        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            schemaRegistry,
            new AvroSerializerConfig
            {
                UseSchemaId = explicitId,
                UseLatestVersion = true,
                AutoRegisterSchemas = true
            });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 1);
        record.Add("name", "explicit");

        int resolvedId = await serializer.WarmupAsync("explicit", record);
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, CreateContext(topic: "explicit"));

        await Assert.That(resolvedId).IsEqualTo(explicitId);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan[1..5])).IsEqualTo(explicitId);
    }

    [Test]
    public async Task Serializer_UseSchemaIdWithJsonSchema_Throws()
    {
        const string Topic = "avro-wrong-format";
        using var schemaRegistry = new MockSchemaRegistryClient();
        int schemaId = await schemaRegistry.RegisterSchemaAsync(
            $"{Topic}-value",
            new RegistrySchema { SchemaType = SchemaType.Json, SchemaString = "{\"type\":\"object\"}" });
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            schemaRegistry,
            new AvroSerializerConfig { UseSchemaId = schemaId });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 1);
        record.Add("name", "wrong-format");

        await Assert.That(async () => await serializer.WarmupAsync(Topic, record))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Serializer_UseSchemaIdWithDifferentAvroSchema_Throws()
    {
        const string Topic = "avro-wrong-writer-schema";
        const string DifferentSchema =
            "{\"type\":\"record\",\"name\":\"DifferentRecord\",\"fields\":[{\"name\":\"id\",\"type\":\"int\"}]}";
        using var schemaRegistry = new MockSchemaRegistryClient();
        int schemaId = await schemaRegistry.RegisterSchemaAsync(
            $"{Topic}-value",
            new RegistrySchema { SchemaType = SchemaType.Avro, SchemaString = DifferentSchema });
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            schemaRegistry,
            new AvroSerializerConfig { UseSchemaId = schemaId });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 1);
        record.Add("name", "wrong-schema");

        await Assert.That(async () => await serializer.WarmupAsync(Topic, record))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("does not match");
    }

    [Test]
    public async Task Serializer_UseLatestVersionWithDifferentAvroSchema_Throws()
    {
        const string Topic = "avro-latest-wrong-writer-schema";
        const string DifferentSchema =
            "{\"type\":\"record\",\"name\":\"DifferentRecord\",\"fields\":[{\"name\":\"id\",\"type\":\"int\"}]}";
        using var schemaRegistry = new MockSchemaRegistryClient();
        _ = await schemaRegistry.RegisterSchemaAsync(
            $"{Topic}-value",
            new RegistrySchema { SchemaType = SchemaType.Avro, SchemaString = DifferentSchema });
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            schemaRegistry,
            new AvroSerializerConfig { UseLatestVersion = true });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 1);
        record.Add("name", "wrong-latest-schema");

        await Assert.That(async () => await serializer.WarmupAsync(Topic, record))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("does not match");
    }

    [Test]
    public async Task Serializer_StandaloneUseLatestValidatesReferencedSchemaWithoutWarmup()
    {
        const string AddressSchemaJson =
            """
            {"type":"record","name":"Address","namespace":"test","fields":[{"name":"city","type":"string"}]}
            """;
        const string RootSchemaJson =
            """
            {"type":"record","name":"ReferencedRoot","namespace":"test","confluent:rules":[{"name":"london","expr":"this.address.city == 'London'"}],"fields":[{"name":"address","type":"test.Address"}]}
            """;
        const string Topic = "avro-standalone-referenced-validation";
        using var schemaRegistry = new MockSchemaRegistryClient();
        _ = await schemaRegistry.RegisterSchemaAsync(
            "standalone-address-value",
            new RegistrySchema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = AddressSchemaJson
            });
        _ = await schemaRegistry.RegisterSchemaAsync(
            $"{Topic}-value",
            new RegistrySchema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = RootSchemaJson,
                References =
                [
                    new SchemaReference
                    {
                        Name = "test.Address",
                        Subject = "standalone-address-value",
                        Version = 1
                    }
                ]
            });
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            schemaRegistry,
            new AvroSerializerConfig
            {
                UseLatestVersion = true,
                ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
            });
        var names = new Avro.SchemaNames();
        var addressSchema = (Avro.RecordSchema)AvroSchema.Parse(AddressSchemaJson, names);
        var rootSchema = (Avro.RecordSchema)AvroSchema.Parse(RootSchemaJson, names);
        var address = new GenericRecord(addressSchema);
        address.Add("city", "Paris");
        var record = new GenericRecord(rootSchema);
        record.Add("address", address);
        var destination = new ArrayBufferWriter<byte>();

        ValidationRulesFailedException exception = Assert.Throws<ValidationRulesFailedException>(() =>
            serializer.Serialize(record, ref destination, CreateContext(Topic)));

        await Assert.That(exception.Violations[0].Rule.Name).IsEqualTo("london");
    }

    [Test]
    public async Task Serializer_WarmupAsync_PreCachesSchemaId()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "warmup");

        // Act - warm up the cache
        int warmupSchemaId = await serializer.WarmupAsync("warmup-topic", record, isKey: false);

        // Serialize using the warmed-up cache
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext("warmup-topic");
        serializer.Serialize(record, ref buffer, context);

        // Assert - the schema ID from warmup should match the one used in serialization
        int serializedSchemaId = BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4));
        await Assert.That(serializedSchemaId).IsEqualTo(warmupSchemaId);
    }

    [Test]
    public async Task Deserializer_WarmupAsync_PreCachesSchema()
    {
        // Arrange
        using var schemaRegistry = new MockSchemaRegistryClient();

        // Pre-register schema
        var schemaObj = new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        int schemaId = await schemaRegistry.RegisterSchemaAsync("test-topic-value", schemaObj);

        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);

        // Act - warm up the cache
        AvroSchema warmedSchema = await deserializer.WarmupAsync(schemaId);

        // Assert - schema was fetched and cached
        await Assert.That(warmedSchema).IsNotNull();
        await Assert.That(warmedSchema.Fullname).IsEqualTo("test.SimpleRecord");

        // Construct wire format manually using the known schemaId to avoid
        // non-determinism from a second serializer interacting with the mock registry
        var avroSchema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var originalRecord = new GenericRecord(avroSchema!);
        originalRecord.Add("id", 42);
        originalRecord.Add("name", "warmup-test");

        byte[] avroPayload = SerializeAvroRecord(originalRecord, avroSchema!);
        byte[] wireFormat = new byte[1 + 4 + avroPayload.Length];
        wireFormat[0] = 0x00; // Magic byte
        BinaryPrimitives.WriteInt32BigEndian(wireFormat.AsSpan(1, 4), schemaId);
        avroPayload.CopyTo(wireFormat.AsSpan(5));

        // Deserialize using the warmed-up cache
        SerializationContext desContext = CreateContext();
        GenericRecord result = deserializer.Deserialize(wireFormat, desContext);

        // Verify deserialization worked correctly
        await Assert.That((int)result["id"]!).IsEqualTo(42);
        await Assert.That((string)result["name"]!).IsEqualTo("warmup-test");
    }

    [Test]
    public async Task Deserializer_UseLatestVersion_SpecificRecordUsesGeneratedFieldIndexes()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        int writerId = await schemaRegistry.RegisterSchemaAsync(
            "test-topic-value",
            new RegistrySchema { SchemaType = SchemaType.Avro, SchemaString = SpecificMigrationRecordSchema });
        await schemaRegistry.RegisterSchemaAsync(
            "test-topic-value",
            new RegistrySchema { SchemaType = SchemaType.Avro, SchemaString = SpecificMigrationReorderedSchema });
        var record = new SpecificMigrationRecord { Name = "Ada", Age = 36 };
        byte[] wire = CreateWireFormat(writerId, SerializeSpecificAvroRecord(record));
        await using var deserializer = new AvroSchemaRegistryDeserializer<SpecificMigrationRecord>(
            schemaRegistry,
            new AvroDeserializerConfig { UseLatestVersion = true });

        SpecificMigrationRecord result = deserializer.Deserialize(wire, CreateContext());

        await Assert.That(result.Name).IsEqualTo("Ada");
        await Assert.That(result.Age).IsEqualTo(36);
    }

    [Test]
    public async Task Serializer_WarmupAsync_RetriesAfterTransientSchemaIdFailure()
    {
        using var schemaRegistry = new MockSchemaRegistryClient
        {
            GetOrRegisterSchemaFailuresRemaining = 1
        };
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "retry");

        await Assert.That(async () => await serializer.WarmupAsync("retry-topic", record))
            .Throws<SchemaRegistryException>();
        await Assert.That(serializer.CachedSchemaIdCount).IsEqualTo(0);

        int schemaId = await serializer.WarmupAsync("retry-topic", record);

        await Assert.That(schemaId).IsGreaterThan(0);
        await Assert.That(serializer.CachedSchemaIdCount).IsEqualTo(1);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task Serializer_WarmupAsync_DoesNotBindSharedFetchToFirstCallerCancellation()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        schemaRegistry.BlockNextGetOrRegisterSchema();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "shared-cancellation");

        using var firstWaiterCts = new CancellationTokenSource();
        Task<int> firstWaiter = serializer.WarmupAsync("shared-topic", record, cancellationToken: firstWaiterCts.Token);
        await schemaRegistry.WaitForBlockedGetOrRegisterSchemaAsync();

        Task<int> secondWaiter = serializer.WarmupAsync("shared-topic", record);
        try
        {
            firstWaiterCts.Cancel();

            await Assert.That(async () => await firstWaiter).Throws<OperationCanceledException>();
        }
        finally
        {
            schemaRegistry.ReleaseBlockedGetOrRegisterSchema();
        }

        int schemaId = await secondWaiter.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(schemaId).IsGreaterThan(0);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Serializer_PrepareAsync_IsAsynchronous_WhenSchemaNotYetCached()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        schemaRegistry.BlockNextGetOrRegisterSchema();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "prepare");

        // Cold path: the schema fetch is in flight, so preparation must be genuinely asynchronous
        // (not blocking a thread) - that is the whole point of the hook.
        ValueTask prepare = serializer.PrepareAsync(record, CreateContext("prepare-topic"));
        await schemaRegistry.WaitForBlockedGetOrRegisterSchemaAsync();
        await Assert.That(prepare.IsCompleted).IsFalse();

        schemaRegistry.ReleaseBlockedGetOrRegisterSchema();
        await prepare;

        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Serializer_PrepareAsync_WhenAlreadyPrepared_CompletesSynchronouslyAndSerializeDoesNotRefetch()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(schemaRegistry);

        var schema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record = new GenericRecord(schema!);
        record.Add("id", 1);
        record.Add("name", "prepare");

        SerializationContext context = CreateContext("prepare-topic");

        // First prepare warms the subject cache with a single registry call.
        await serializer.PrepareAsync(record, context);
        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(1);

        // Once warmed, prepare completes synchronously (no allocation, no registry call) so the
        // producer's fast path stays synchronous.
        ValueTask warm = serializer.PrepareAsync(record, context);
        await Assert.That(warm.IsCompletedSuccessfully).IsTrue();
        await warm;

        // And the synchronous serialize now runs against the cached schema id without re-fetching.
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, context);

        await Assert.That(schemaRegistry.GetOrRegisterSchemaCallCount).IsEqualTo(1);
        await Assert.That(buffer.WrittenCount).IsGreaterThan(5); // magic byte + 4-byte schema id + payload
    }

    [Test]
    public async Task Serializer_PrepareAsync_WithRuleExecutor_CachesRegisteredRuleMetadata()
    {
        using var schemaRegistry = new MockSchemaRegistryClient
        {
            LookupRequiresRuleSetPresenceMatch = true
        };
        var registeredSchema = new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema,
            RuleSet = new SchemaRuleSet
            {
                DomainRules =
                [
                    new SchemaRule
                    {
                        Name = "registered-rule",
                        Kind = SchemaRuleKind.Transform,
                        Mode = SchemaRuleMode.Write,
                        Type = "TEST"
                    }
                ]
            }
        };
        await schemaRegistry.RegisterSchemaAsync("prepare-rules-value", registeredSchema);
        var ruleExecutor = new CapturingRuleExecutor();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            schemaRegistry,
            new AvroSerializerConfig
            {
                AutoRegisterSchemas = false,
                RuleExecutor = ruleExecutor
            });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 1);
        record.Add("name", "rules");
        SerializationContext context = CreateContext("prepare-rules");

        await serializer.PrepareAsync(record, context);
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref buffer, context);

        await Assert.That(ruleExecutor.SerializeContext!.Schema).IsSameReferenceAs(registeredSchema);
        // PrepareAsync resolves the registered subject and its rule metadata together, so no
        // redundant schema-by-ID request is needed before the cached serialization path runs.
        await Assert.That(schemaRegistry.GetSchemaCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task Deserializer_WarmupAsync_RetriesAfterTransientSchemaFetchFailure()
    {
        using var schemaRegistry = new MockSchemaRegistryClient
        {
            GetSchemaFailuresRemaining = 1
        };
        int schemaId = await schemaRegistry.RegisterSchemaAsync("retry-topic-value", new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        });
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);

        await Assert.That(async () => await deserializer.WarmupAsync(schemaId))
            .Throws<SchemaRegistryException>();

        AvroSchema schema = await deserializer.WarmupAsync(schemaId);

        await Assert.That(schema.Fullname).IsEqualTo("test.SimpleRecord");
        await Assert.That(schemaRegistry.GetSchemaCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task Deserializer_CachesGenericDatumReader_ForSameSchemaPair()
    {
        using var schemaRegistry = new MockSchemaRegistryClient();

        var schemaObj = new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        };
        int schemaId = await schemaRegistry.RegisterSchemaAsync("test-topic-value", schemaObj);

        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(schemaRegistry);
        await deserializer.WarmupAsync(schemaId);

        var avroSchema = AvroSchema.Parse(SimpleRecordSchema) as Avro.RecordSchema;
        var record1 = new GenericRecord(avroSchema!);
        record1.Add("id", 1);
        record1.Add("name", "first");

        var record2 = new GenericRecord(avroSchema!);
        record2.Add("id", 2);
        record2.Add("name", "second");

        byte[] wireFormat1 = CreateWireFormat(schemaId, SerializeAvroRecord(record1, avroSchema!));
        byte[] wireFormat2 = CreateWireFormat(schemaId, SerializeAvroRecord(record2, avroSchema!));
        SerializationContext context = CreateContext();

        deserializer.Deserialize(wireFormat1, context);
        deserializer.Deserialize(wireFormat2, context);

        await Assert.That(deserializer.CachedGenericReaderCount).IsEqualTo(1);
        await Assert.That(deserializer.CachedSpecificReaderCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Deserializer_GuidTopicChurn_BoundsGenericDatumReaders(bool useReaderSchema)
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("churn-value", new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 42);
        record.Add("name", "churn");
        byte[] payload = SerializeAvroRecord(record, schema);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header,
                ReaderSchema = useReaderSchema ? SimpleRecordSchema : null
            });

        // Two passes revisit evicted GUID/topic entries and force schema reparsing.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int topic = 0; topic < 1100; topic++)
            {
                GenericRecord result = deserializer.Deserialize(payload, CreateGuidChurnContext(schemaId, topic));
                await Assert.That((int)result["id"]).IsEqualTo(42);
                await Assert.That((string)result["name"]).IsEqualTo("churn");
            }

            await Assert.That(deserializer.CachedGenericReaderCount).IsLessThanOrEqualTo(1024);
        }
    }

    [Test]
    public async Task Deserializer_GuidTopicChurn_BoundsSpecificDatumReaders()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("churn-value", new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SpecificMigrationRecordSchema
        });
        var record = new SpecificMigrationRecord { Name = "churn", Age = 42 };
        byte[] payload = SerializeSpecificAvroRecord(record);
        await using var deserializer = new AvroSchemaRegistryDeserializer<SpecificMigrationRecord>(
            registry,
            new AvroDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header });

        for (int pass = 0; pass < 2; pass++)
        {
            for (int topic = 0; topic < 1100; topic++)
            {
                SpecificMigrationRecord result = deserializer.Deserialize(payload, CreateGuidChurnContext(schemaId, topic));
                await Assert.That(result.Name).IsEqualTo("churn");
                await Assert.That(result.Age).IsEqualTo(42);
            }

            await Assert.That(deserializer.CachedSpecificReaderCount).IsLessThanOrEqualTo(1024);
        }
    }

    [Test]
    public async Task Deserializer_ConcurrentGuidReaderInsertion_KeepsCacheBounded()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("churn-value", new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SimpleRecordSchema
        });
        var schema = (Avro.RecordSchema)AvroSchema.Parse(SimpleRecordSchema);
        var record = new GenericRecord(schema);
        record.Add("id", 42);
        record.Add("name", "concurrent");
        byte[] payload = SerializeAvroRecord(record, schema);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header });
        for (int topic = 0; topic < 1024; topic++)
        {
            _ = deserializer.Deserialize(payload, CreateGuidChurnContext(schemaId, topic));
        }

        // Resolve schemas sequentially: Apache Avro parsing is not thread-safe. Each worker
        // receives its own parsed writer schema, and only reader insertion/eviction races.
        var contexts = new SerializationContext[64];
        var preparer = (IAsyncDeserializerPreparer<GenericRecord>)deserializer;
        for (int i = 0; i < contexts.Length; i++)
        {
            contexts[i] = CreateGuidChurnContext(schemaId, 1024 + i);
            await preparer.PrepareAsync(payload, contexts[i], CancellationToken.None);
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new Task<GenericRecord>[contexts.Length];
        for (int i = 0; i < tasks.Length; i++)
        {
            SerializationContext context = contexts[i];
            tasks[i] = Task.Run(async () =>
            {
                await start.Task;
                return deserializer.Deserialize(payload, context);
            });
        }

        start.SetResult();
        GenericRecord[] results = await Task.WhenAll(tasks);
        foreach (GenericRecord result in results)
        {
            await Assert.That((int)result["id"]).IsEqualTo(42);
        }

        await Assert.That(deserializer.CachedGenericReaderCount).IsLessThanOrEqualTo(1024);
        await Assert.That(deserializer.CachedGenericReaderCount).IsGreaterThan(0);
    }

    private static SerializationContext CreateGuidChurnContext(int schemaId, int topic)
    {
        return new()
        {
            Topic = $"churn-{topic}",
            Component = SerializationComponent.Value,
            Headers = new Headers().Add(new Header(
                SchemaIdentityHeaderNames.Value,
                SchemaIdentityFraming.CreateSchemaGuidFrame(
                    new Guid(schemaId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))))
        };
    }

    [Test]
    public async Task PooledMemoryStream_ResetWithOffset_ReadsOnlyRequestedRange()
    {
        var stream = new PooledMemoryStream([]);
        byte[] source = new byte[] { 9, 1, 2, 3, 8 };
        byte[] buffer = new byte[5];

        stream.Reset(source, offset: 1, length: 3);
        int count = stream.Read(buffer, 0, buffer.Length);

        await Assert.That(count).IsEqualTo(3);
        await Assert.That(buffer.AsSpan(0, count).ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3 });
    }

    private static byte[] CreateWireFormat(int schemaId, byte[] avroPayload)
    {
        byte[] wireFormat = new byte[1 + 4 + avroPayload.Length];
        wireFormat[0] = 0x00;
        BinaryPrimitives.WriteInt32BigEndian(wireFormat.AsSpan(1, 4), schemaId);
        avroPayload.CopyTo(wireFormat.AsSpan(5));
        return wireFormat;
    }

    private static async Task AssertSerializedPayloadMatchesApache(
        AvroSchemaRegistrySerializer<GenericRecord> serializer,
        Avro.RecordSchema schema,
        GenericRecord record)
    {
        byte[] expected = SerializeAvroRecord(record, schema);
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(record, ref buffer, CreateContext());

        await Assert.That(buffer.WrittenSpan.Slice(5).SequenceEqual(expected)).IsTrue();
    }

    private static byte[] SerializeSpecificAvroRecord(ISpecificRecord record)
    {
        using var stream = new MemoryStream();
        var writer = new SpecificDefaultWriter(record.Schema);
        writer.Write(record.Schema, record, new BinaryEncoder(stream));
        return stream.ToArray();
    }

    private static async Task AssertSerializedPayloadMatches(
        AvroSchemaRegistrySerializer<GenericRecord> serializer,
        Avro.RecordSchema schema,
        GenericRecord actualRecord,
        GenericRecord expectedRecord)
    {
        byte[] expected = SerializeAvroRecord(expectedRecord, schema);
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(actualRecord, ref buffer, CreateContext());

        await Assert.That(buffer.WrittenSpan.Slice(5).SequenceEqual(expected)).IsTrue();
    }

    private sealed class StringBytesLogicalType() : Avro.Util.LogicalType(LogicalName)
    {
        internal const string LogicalName = "dekaf-string-bytes";

        public override object ConvertToBaseValue(object logicalValue, Avro.LogicalSchema schema)
        {
            return Encoding.UTF8.GetBytes((string)logicalValue);
        }

        public override object ConvertToLogicalValue(object baseValue, Avro.LogicalSchema schema)
        {
            return Encoding.UTF8.GetString((byte[])baseValue);
        }

        public override Type GetCSharpType(bool nullible)
        {
            return typeof(string);
        }

        public override bool IsInstanceOfLogicalType(object logicalValue)
        {
            return logicalValue is string value && value.StartsWith("logical-", StringComparison.Ordinal);
        }
    }

    private sealed class IntBytesLogicalType() : Avro.Util.LogicalType(LogicalName)
    {
        internal const string LogicalName = "dekaf-int-bytes";

        public override object ConvertToBaseValue(object logicalValue, Avro.LogicalSchema schema)
        {
            return BitConverter.GetBytes((int)logicalValue);
        }

        public override object ConvertToLogicalValue(object baseValue, Avro.LogicalSchema schema)
        {
            return BitConverter.ToInt32((byte[])baseValue);
        }

        public override Type GetCSharpType(bool nullible)
        {
            return typeof(int);
        }

        public override bool IsInstanceOfLogicalType(object logicalValue)
        {
            return logicalValue is int;
        }
    }

    private sealed class NonGenericIntValues : Collection<int>
    {
        internal NonGenericIntValues() : base(new List<int> { 1, 2 })
        {
        }
    }

    private sealed class IntListBytesLogicalType() : Avro.Util.LogicalType(LogicalName)
    {
        internal const string LogicalName = "dekaf-int-list-bytes";

        public override object ConvertToBaseValue(object logicalValue, Avro.LogicalSchema schema)
        {
            return new byte[] { (byte)((IList<int>)logicalValue).Count };
        }

        public override object ConvertToLogicalValue(object baseValue, Avro.LogicalSchema schema)
        {
            throw new NotSupportedException();
        }

        public override Type GetCSharpType(bool nullible)
        {
            return typeof(IList<int>);
        }

        public override bool IsInstanceOfLogicalType(object logicalValue)
        {
            return logicalValue is IList<int> { Count: > 0 } values && values[0] < 0;
        }
    }

    private interface ICustomLogicalValue;

    private readonly record struct CustomLogicalValue(int Value) : ICustomLogicalValue;

    private sealed class ThrowingNonGenericIndexerValues()
        : Collection<CustomLogicalValue>([new(1)]), System.Collections.IList
    {
        object? System.Collections.IList.this[int index]
        {
            get
            {
                throw new InvalidOperationException("The non-generic indexer must not be read.");
            }
            set
            {
                throw new NotSupportedException();
            }
        }
    }

    private sealed class CustomStructBytesLogicalType() : Avro.Util.LogicalType(LogicalName)
    {
        internal const string LogicalName = "dekaf-custom-struct-bytes";

        public override object ConvertToBaseValue(object logicalValue, Avro.LogicalSchema schema)
        {
            return BitConverter.GetBytes(((CustomLogicalValue)logicalValue).Value);
        }

        public override object ConvertToLogicalValue(object baseValue, Avro.LogicalSchema schema)
        {
            return new CustomLogicalValue(BitConverter.ToInt32((byte[])baseValue));
        }

        public override Type GetCSharpType(bool nullible)
        {
            return typeof(CustomLogicalValue);
        }

        public override bool IsInstanceOfLogicalType(object logicalValue)
        {
            return logicalValue is CustomLogicalValue;
        }
    }

    private sealed class CustomStructInterfaceBytesLogicalType() : Avro.Util.LogicalType(LogicalName)
    {
        internal const string LogicalName = "dekaf-custom-struct-interface-bytes";

        public override object ConvertToBaseValue(object logicalValue, Avro.LogicalSchema schema)
        {
            return BitConverter.GetBytes(((CustomLogicalValue)logicalValue).Value);
        }

        public override object ConvertToLogicalValue(object baseValue, Avro.LogicalSchema schema)
        {
            return new CustomLogicalValue(BitConverter.ToInt32((byte[])baseValue));
        }

        public override Type GetCSharpType(bool nullible)
        {
            return typeof(ICustomLogicalValue);
        }

        public override bool IsInstanceOfLogicalType(object logicalValue)
        {
            return logicalValue is CustomLogicalValue;
        }
    }

    private sealed class ComparableBytesLogicalType() : Avro.Util.LogicalType(LogicalName)
    {
        internal const string LogicalName = "dekaf-comparable-bytes";

        public override object ConvertToBaseValue(object logicalValue, Avro.LogicalSchema schema)
        {
            return Encoding.UTF8.GetBytes((string)logicalValue);
        }

        public override object ConvertToLogicalValue(object baseValue, Avro.LogicalSchema schema)
        {
            return Encoding.UTF8.GetString((byte[])baseValue);
        }

        public override Type GetCSharpType(bool nullible)
        {
            return typeof(IComparable);
        }

        public override bool IsInstanceOfLogicalType(object logicalValue)
        {
            return logicalValue is string value && value.StartsWith("logical-", StringComparison.Ordinal);
        }
    }

    private sealed class IntListStringLogicalType() : Avro.Util.LogicalType(LogicalName)
    {
        internal const string LogicalName = "dekaf-int-list-string";

        public override object ConvertToBaseValue(object logicalValue, Avro.LogicalSchema schema)
        {
            return "list";
        }

        public override object ConvertToLogicalValue(object baseValue, Avro.LogicalSchema schema)
        {
            throw new NotSupportedException();
        }

        public override Type GetCSharpType(bool nullible)
        {
            return typeof(List<int>);
        }

        public override bool IsInstanceOfLogicalType(object logicalValue)
        {
            return logicalValue is List<int>;
        }
    }

    private sealed class StringTextLogicalType() : Avro.Util.LogicalType(LogicalName)
    {
        internal const string LogicalName = "dekaf-string-text";

        public override object ConvertToBaseValue(object logicalValue, Avro.LogicalSchema schema)
        {
            return logicalValue;
        }

        public override object ConvertToLogicalValue(object baseValue, Avro.LogicalSchema schema)
        {
            return baseValue;
        }

        public override Type GetCSharpType(bool nullible)
        {
            return typeof(string);
        }

        public override bool IsInstanceOfLogicalType(object logicalValue)
        {
            return logicalValue is string value && value.StartsWith("text-", StringComparison.Ordinal);
        }
    }

    private sealed class SpecificScalarRecord : ISpecificRecord
    {
        public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(SpecificScalarRecordSchema);

        public bool Enabled
        {
            get; init;
        }
        public int Count
        {
            get; init;
        }
        public long Sequence
        {
            get; init;
        }
        public float Ratio
        {
            get; init;
        }
        public double Total
        {
            get; init;
        }
        public string Name
        {
            get; init;
        } = string.Empty;
        public byte[] Payload
        {
            get; init;
        } = [];
        public AvroSchema Schema => _SCHEMA;

        public object? Get(int fieldPos)
        {
            return fieldPos switch
            {
                0 => null,
                1 => Enabled,
                2 => Count,
                3 => Sequence,
                4 => Ratio,
                5 => Total,
                6 => Name,
                7 => Payload,
                _ => throw new ArgumentOutOfRangeException(nameof(fieldPos))
            };
        }

        public void Put(int fieldPos, object fieldValue)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SpecificArrayRecord : ISpecificRecord
    {
        public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(SpecificArrayRecordSchema);

        public int[] Values
        {
            get; init;
        } = [];
        public AvroSchema Schema => _SCHEMA;

        public object Get(int fieldPos)
        {
            return fieldPos == 0
                ? Values
                : throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }

        public void Put(int fieldPos, object fieldValue)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SpecificMissingPropertyRecord : ISpecificRecord
    {
        public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(SpecificMissingPropertySchema);

        public AvroSchema Schema => _SCHEMA;
        public object Get(int fieldPos)
        {
            throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }
        public void Put(int fieldPos, object fieldValue)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SpecificMismatchedPropertyRecord : ISpecificRecord
    {
        public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(SpecificMismatchedPropertySchema);

        public long Count
        {
            get; init;
        }
        public AvroSchema Schema => _SCHEMA;
        public object Get(int fieldPos)
        {
            return fieldPos == 0
                ? Count
                : throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }
        public void Put(int fieldPos, object fieldValue)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SpecificCaseInsensitivePropertyRecord : ISpecificRecord
    {
        public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(SpecificCaseInsensitivePropertySchema);

        public int UserId
        {
            get; init;
        }
        public AvroSchema Schema => _SCHEMA;
        public object Get(int fieldPos)
        {
            return fieldPos == 0
                ? UserId
                : throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }
        public void Put(int fieldPos, object fieldValue)
        {
            throw new NotSupportedException();
        }
    }

    private class SpecificVirtualPropertyRecord : ISpecificRecord
    {
        public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(SpecificVirtualPropertySchema);

        public virtual int Count
        {
            get; init;
        }
        public AvroSchema Schema => _SCHEMA;
        public object Get(int fieldPos)
        {
            return fieldPos == 0
                ? Count
                : throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }
        public void Put(int fieldPos, object fieldValue)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SpecificVirtualPropertyDerivedRecord : SpecificVirtualPropertyRecord
    {
        public override int Count
        {
            get; init;
        }
    }

    private class SpecificAmbiguousPropertyBase
    {
        public long Count
        {
            get; init;
        }
    }

    private sealed class SpecificAmbiguousPropertyRecord : SpecificAmbiguousPropertyBase, ISpecificRecord
    {
        public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(SpecificAmbiguousPropertySchema);

        public new int Count
        {
            get; init;
        }
        public AvroSchema Schema => _SCHEMA;
        public object Get(int fieldPos)
        {
            return fieldPos == 0
                ? Count
                : throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }
        public void Put(int fieldPos, object fieldValue)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SpecificAliasedPropertyRecord : ISpecificRecord
    {
        public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(SpecificAliasedPropertySchema);

        public string Name
        {
            get; init;
        } = string.Empty;
        public AvroSchema Schema => _SCHEMA;
        public object Get(int fieldPos)
        {
            return fieldPos is 0 or 1
                ? Name
                : throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }
        public void Put(int fieldPos, object fieldValue)
        {
            throw new NotSupportedException();
        }
    }
}

public sealed class SpecificMigrationRecord : ISpecificRecord
{
    public static readonly AvroSchema _SCHEMA = AvroSchema.Parse(AvroSerializerTests.SpecificMigrationRecordSchema);

    public string Name
    {
        get; set;
    } = string.Empty;
    public int Age
    {
        get; set;
    }
    public AvroSchema Schema => _SCHEMA;

    public object Get(int fieldPos)
    {
        return fieldPos switch
        {
            0 => Name,
            1 => Age,
            _ => throw new ArgumentOutOfRangeException(nameof(fieldPos))
        };
    }

    public void Put(int fieldPos, object fieldValue)
    {
        switch (fieldPos)
        {
            case 0:
                Name = (string)fieldValue;
                break;
            case 1:
                Age = (int)fieldValue;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fieldPos));
        }
    }
}
