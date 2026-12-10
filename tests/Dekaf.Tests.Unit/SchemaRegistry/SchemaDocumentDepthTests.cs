using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Avro.Generic;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.SchemaRegistry.Json;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;
using RegistrySchema = Dekaf.SchemaRegistry.Schema;

namespace Dekaf.Tests.Unit.SchemaRegistry;

/// <summary>Schemas nested deeper than the JSON parsers' default depth of 64.</summary>
public sealed class SchemaDocumentDepthTests
{
    // Each nested Avro record adds three JSON levels, so 30 records nest about 91 levels deep.
    private const int DeepRecordCount = 30;

    // 100 nested Avro records nest about 301 JSON levels deep, beyond the default limit of 256.
    private const int VeryDeepRecordCount = 100;

    // Each nested JSON Schema object adds two JSON levels, so 40 objects nest about 81 levels deep.
    private const int DeepObjectCount = 40;

    private static readonly SerializationContext s_context = new()
    {
        Topic = "deep-schemas",
        Component = SerializationComponent.Value
    };

    private static readonly string[] s_ordinaryAvroSchemas =
    [
        """
        {"type":"record","name":"Order","namespace":"shop","doc":"An order","fields":[
          {"name":"id","type":"long"},
          {"name":"status","type":{"type":"enum","name":"Status","symbols":["NEW","DONE"]},"default":"NEW"},
          {"name":"tags","type":{"type":"array","items":"string"}},
          {"name":"totals","type":{"type":"map","values":"double"}},
          {"name":"note","type":["null","string"],"default":null},
          {"name":"hash","type":{"type":"fixed","name":"Hash","size":4}},
          {"name":"amount","type":{"type":"bytes","logicalType":"decimal","precision":9,"scale":2}},
          {"name":"custom","type":"int","x-prop":{"nested":[1,2]}}
        ]}
        """,
        """["null","int",{"type":"record","name":"R","fields":[]}]""",
        """{"type":"long","logicalType":"timestamp-millis"}""",
        "  {\"type\":\"string\"}  ",
    ];

    [Test]
    public async Task AvroSchemaParser_ParsesSchemaDeeperThanApacheAvroDefault()
    {
        string json = CreateNestedAvroRecordSchema(DeepRecordCount);

        await Assert.That(() => AvroSchema.Parse(json)).Throws<Newtonsoft.Json.JsonReaderException>();

        AvroSchema parsed = AvroSchemaParser.Parse(json, SchemaDocumentDepth.DefaultMax);

        await Assert.That(CountNestedRecords(parsed)).IsEqualTo(DeepRecordCount);
    }

    [Test]
    public async Task AvroSchemaParser_RejectsSchemaDeeperThanConfiguredDepth()
    {
        string json = CreateNestedAvroRecordSchema(DeepRecordCount);

        await Assert.That(() => AvroSchemaParser.Parse(json, maxDepth: 64))
            .Throws<Newtonsoft.Json.JsonReaderException>()
            .WithMessageContaining("MaxDepth of 64");
    }

    [Test]
    public async Task AvroSchemaParser_MatchesApacheAvroForOrdinarySchemas()
    {
        foreach (string json in s_ordinaryAvroSchemas)
        {
            var expected = AvroSchema.Parse(json);
            AvroSchema actual = AvroSchemaParser.Parse(json, SchemaDocumentDepth.DefaultMax);

            await Assert.That(actual.ToString()).IsEqualTo(expected.ToString());
            await Assert.That(Avro.SchemaNormalization.ToParsingForm(actual))
                .IsEqualTo(Avro.SchemaNormalization.ToParsingForm(expected));
        }
    }

    [Test]
    public async Task AvroSchemaParser_ResolvesNamesLikeApacheAvro()
    {
        const string Referenced = """{"type":"record","name":"Address","namespace":"shop","fields":[{"name":"city","type":"string"}]}""";
        const string Root = """{"type":"record","name":"Order","namespace":"shop","fields":[{"name":"ship","type":"Address"}]}""";

        var apacheNames = new Avro.SchemaNames();
        _ = AvroSchema.Parse(Referenced, apacheNames);
        var expected = AvroSchema.Parse(Root, apacheNames);
        var names = new Avro.SchemaNames();
        _ = AvroSchemaParser.Parse(Referenced, names, SchemaDocumentDepth.DefaultMax);
        AvroSchema actual = AvroSchemaParser.Parse(Root, names, SchemaDocumentDepth.DefaultMax);

        await Assert.That(actual.ToString()).IsEqualTo(expected.ToString());
        await Assert.That(names.Contains(new Avro.SchemaName("Address", "shop", null, null))).IsTrue();
    }

    [Test]
    [Arguments("int")]
    [Arguments("\"string\"")]
    [Arguments(" \"long\" ")]
    public async Task AvroSchemaParser_ParsesPrimitivesLikeApacheAvro(string json)
    {
        var expected = AvroSchema.Parse(json);
        AvroSchema actual = AvroSchemaParser.Parse(json, SchemaDocumentDepth.DefaultMax);

        await Assert.That(actual.Tag).IsEqualTo(expected.Tag);
        await Assert.That(actual.ToString()).IsEqualTo(expected.ToString());
    }

    [Test]
    [Arguments("""{"type":"int"} trailing""")]
    [Arguments("""{"type":"int"}}""")]
    [Arguments("""{"type":"int"} {"type":"long"}""")]
    [Arguments("""{"type":""")]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"a","type":"Missing"}]}""")]
    [Arguments("notAType")]
    [Arguments("shop.Address")]
    [Arguments("42")]
    public async Task AvroSchemaParser_RejectsInvalidSchemasLikeApacheAvro(string json)
    {
        Exception expected = CaptureException(() => AvroSchema.Parse(json));
        Exception actual = CaptureException(() => AvroSchemaParser.Parse(json, SchemaDocumentDepth.DefaultMax));

        await Assert.That(actual.GetType()).IsEqualTo(expected.GetType());
        await Assert.That(actual.Message).IsEqualTo(expected.Message);
    }

    [Test]
    [Arguments("""["int",]""")]
    [Arguments("""{"type":"int"} // comment""")]
    public async Task AvroSchemaParser_AcceptsLenientInputLikeApacheAvro(string json)
    {
        var expected = AvroSchema.Parse(json);
        AvroSchema actual = AvroSchemaParser.Parse(json, SchemaDocumentDepth.DefaultMax);

        await Assert.That(actual.ToString()).IsEqualTo(expected.ToString());
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task AvroSchemaParser_RejectsEmptyInputLikeApacheAvro(string? json)
    {
        await Assert.That(() => AvroSchemaParser.Parse(json!, SchemaDocumentDepth.DefaultMax))
            .Throws<ArgumentNullException>();
        await Assert.That(() => AvroSchemaParser.Parse(json!, new Avro.SchemaNames(), SchemaDocumentDepth.DefaultMax))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task AvroWriterSchema_ParsesDeepSchemaAndHonorsConfiguredDepth()
    {
        string json = CreateNestedAvroRecordSchema(DeepRecordCount);

        var parsed = AvroWriterSchema.Parse(json);

        int depth = 0;
        AvroWriterSchema current = parsed;
        while (current.Tag == AvroWriterSchemaTag.Record)
        {
            depth++;
            current = current.Fields[0].Schema;
        }

        await Assert.That(depth).IsEqualTo(DeepRecordCount);
        await Assert.That(() => AvroWriterSchema.Parse(json, maxDepth: 64))
            .Throws<Avro.SchemaParseException>();
    }

    [Test]
    public async Task AvroInlineRuleValidatorProvider_ResolvesDeepSchema()
    {
        RegistrySchema schema = CreateAvroRegistrySchema(CreateNestedAvroRecordSchema(DeepRecordCount));

        AvroSchema resolved = new AvroInlineRuleValidatorProvider().GetResolvedSchema(schema);

        await Assert.That(CountNestedRecords(resolved)).IsEqualTo(DeepRecordCount);
        await Assert.That(() => new AvroInlineRuleValidatorProvider(maxSchemaDepth: 64)
                .GetResolvedSchema(CreateAvroRegistrySchema(CreateNestedAvroRecordSchema(DeepRecordCount))))
            .Throws<Newtonsoft.Json.JsonReaderException>();
    }

    [Test]
    public async Task GenericAvroSerdes_RoundTripDeepSchema()
    {
        var schema = (Avro.RecordSchema)AvroSchemaParser.Parse(
            CreateNestedAvroRecordSchema(DeepRecordCount),
            SchemaDocumentDepth.DefaultMax);
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(registry);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(registry);
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(CreateNestedRecord(schema, leaf: 42), ref buffer, s_context);
        GenericRecord result = deserializer.Deserialize(buffer.WrittenMemory, s_context);

        object current = result;
        for (int level = 0; level < DeepRecordCount; level++)
        {
            current = ((GenericRecord)current)["child"];
        }

        await Assert.That(current).IsEqualTo(42);
    }

    [Test]
    public async Task GenericAvroDeserializer_RejectsDeepSchemaAboveConfiguredDepth()
    {
        var schema = (Avro.RecordSchema)AvroSchemaParser.Parse(
            CreateNestedAvroRecordSchema(DeepRecordCount),
            SchemaDocumentDepth.DefaultMax);
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(registry);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig { MaxSchemaDocumentDepth = 64 });
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(CreateNestedRecord(schema, leaf: 42), ref buffer, s_context);
        ReadOnlyMemory<byte> payload = buffer.WrittenMemory;

        await Assert.That(() => deserializer.Deserialize(payload, s_context)).Throws<Exception>();
    }

    [Test]
    public async Task GenericAvroDeserializer_ParsesDeepReaderSchema()
    {
        string json = CreateNestedAvroRecordSchema(DeepRecordCount);
        using var registry = new MockSchemaRegistryClient();

        await Assert.That(() => new AvroSchemaRegistryDeserializer<GenericRecord>(
                registry,
                new AvroDeserializerConfig { ReaderSchema = json, MaxSchemaDocumentDepth = 64 }))
            .Throws<Newtonsoft.Json.JsonReaderException>();

        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig { ReaderSchema = json });
    }

    [Test]
    public async Task PocoAvroDeserializer_ReadsRecordWhoseWriterSchemaIsDeep()
    {
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync(
            "deep-schemas-value",
            CreateAvroRegistrySchema(CreateDeepPocoWriterSchema()));
        byte[] wire = new byte[64];
        BinaryPrimitives.WriteInt32BigEndian(wire.AsSpan(1, 4), schemaId);
        var writer = new AvroValueWriter(wire.AsSpan(5));
        writer.WriteInt32(42);
        writer.WriteString("Ada");
        writer.WriteInt32(7);
        ReadOnlyMemory<byte> payload = wire.AsMemory(0, 5 + writer.WrittenCount);
        await using AvroPocoSchemaRegistryDeserializer<PocoWireRecord, PocoWireRecord.AvroCodec> deserializer =
            PocoWireRecord.CreateAvroDeserializer(registry);
        await using AvroPocoSchemaRegistryDeserializer<PocoWireRecord, PocoWireRecord.AvroCodec> shallowDeserializer =
            PocoWireRecord.CreateAvroDeserializer(registry, new AvroDeserializerConfig { MaxSchemaDocumentDepth = 64 });

        PocoWireRecord actual = deserializer.Deserialize(payload, s_context);

        await Assert.That(actual.Id).IsEqualTo(42);
        await Assert.That(actual.Name).IsEqualTo("Ada");
        await Assert.That(() => shallowDeserializer.Deserialize(payload, s_context)).Throws<Exception>();
    }

    [Test]
    public async Task AvroSerdes_RejectNonPositiveMaxSchemaDocumentDepth()
    {
        using var registry = new MockSchemaRegistryClient();
        var serializerConfig = new AvroSerializerConfig { MaxSchemaDocumentDepth = 0 };
        var deserializerConfig = new AvroDeserializerConfig { MaxSchemaDocumentDepth = -1 };

        await Assert.That(() => new AvroSchemaRegistrySerializer<GenericRecord>(registry, serializerConfig))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new AvroSchemaRegistryDeserializer<GenericRecord>(registry, deserializerConfig))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => PocoWireRecord.CreateAvroSerializer(registry, serializerConfig))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => PocoWireRecord.CreateAvroDeserializer(registry, deserializerConfig))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AvroConfigs_DefaultMaxSchemaDocumentDepthIs256()
    {
        await Assert.That(new AvroSerializerConfig().MaxSchemaDocumentDepth).IsEqualTo(256);
        await Assert.That(new AvroDeserializerConfig().MaxSchemaDocumentDepth).IsEqualTo(256);
        await Assert.That(new JsonSchemaSerializerConfig().MaxSchemaDocumentDepth).IsEqualTo(256);
        await Assert.That(new StreamingJsonSchemaValidatorOptions().MaxSchemaDocumentDepth).IsEqualTo(256);
    }

    [Test]
    public async Task SubjectNameResolver_ReadsRecordNameOfDeepSchema()
    {
        RegistrySchema schema = CreateAvroRegistrySchema(CreateNestedAvroRecordSchema(DeepRecordCount));

        await Assert.That(SubjectNameResolver.GetRecordName(schema, "fallback")).IsEqualTo("deep.Level0");
        await Assert.That(SubjectNameResolver.GetRecordName(schema, "fallback", maxSchemaDepth: 64))
            .IsEqualTo("fallback");
    }

    [Test]
    public async Task DeserializerSubjectNameCache_ReadsRecordNameAtConfiguredDepth()
    {
        // About 301 JSON levels: deeper than the default limit of 256.
        RegistrySchema schema = CreateAvroRegistrySchema(CreateNestedAvroRecordSchema(VeryDeepRecordCount));
        using var registry = new MockSchemaRegistryClient();
        DeserializerSubjectNameCache defaultDepth = DeserializerSubjectNameCache.Create(
            registry,
            SubjectNameStrategy.RecordName,
            customStrategy: null,
            asyncStrategy: null,
            useLegacySubjectNames: false)!;
        DeserializerSubjectNameCache raisedDepth = DeserializerSubjectNameCache.Create(
            registry,
            SubjectNameStrategy.RecordName,
            customStrategy: null,
            asyncStrategy: null,
            useLegacySubjectNames: false,
            maxSchemaDocumentDepth: 512)!;

        await Assert.That(raisedDepth.ResolveSubjectName(schema, "topic", isKey: false, "fallback"))
            .IsEqualTo("deep.Level0");
        await Assert.That(defaultDepth.ResolveSubjectName(schema, "topic", isKey: false, "fallback"))
            .IsEqualTo("fallback");
    }

    [Test]
    public async Task GenericAvroDeserializer_UsesConfiguredDepthForRecordNameSubject()
    {
        var schema = (Avro.RecordSchema)AvroSchemaParser.Parse(
            CreateNestedAvroRecordSchema(VeryDeepRecordCount),
            maxDepth: 512);
        using var registry = new MockSchemaRegistryClient();
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registry,
            new AvroSerializerConfig
            {
                SubjectNameStrategy = SubjectNameStrategy.RecordName,
                MaxSchemaDocumentDepth = 512
            });
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registry,
            new AvroDeserializerConfig
            {
                SubjectNameStrategy = SubjectNameStrategy.RecordName,
                UseLatestVersion = true,
                MaxSchemaDocumentDepth = 512
            });
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(CreateNestedRecord(schema, leaf: 42), ref buffer, s_context);

        GenericRecord result = deserializer.Deserialize(buffer.WrittenMemory, s_context);

        object current = result;
        for (int level = 0; level < VeryDeepRecordCount; level++)
        {
            current = ((GenericRecord)current)["child"];
        }

        await Assert.That(current).IsEqualTo(42);
    }

    [Test]
    public async Task JsonSchemaValidator_ValidatesAgainstDeepSchema()
    {
        using var registry = new MockSchemaRegistryClient();
        IJsonSchemaValidator validator = new StreamingJsonSchemaValidatorFactory(registry)
            .GetOrCreate(CreateJsonRegistrySchema(CreateNestedJsonSchema(DeepObjectCount)));

        validator.Validate(CreateNestedJsonPayload(DeepObjectCount, "1"), 1);

        await Assert.That(() => validator.Validate(CreateNestedJsonPayload(DeepObjectCount, "\"text\""), 1))
            .Throws<JsonSchemaValidationException>();
    }

    [Test]
    public async Task JsonSchemaValidator_RejectsSchemaDeeperThanConfiguredDocumentDepth()
    {
        using var registry = new MockSchemaRegistryClient();
        var factory = new StreamingJsonSchemaValidatorFactory(
            registry,
            new StreamingJsonSchemaValidatorOptions { MaxSchemaDocumentDepth = 64 });
        RegistrySchema schema = CreateJsonRegistrySchema(CreateNestedJsonSchema(DeepObjectCount));

        InvalidOperationException? exception = await Assert.That(() => factory.GetOrCreate(schema))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.InnerException).IsTypeOf<JsonException>();
    }

    [Test]
    public async Task JsonSchemaValidator_ValidatesPayloadsDeeperThan128WhenSchemaDepthAllows()
    {
        const int Depth = 150;
        using var registry = new MockSchemaRegistryClient();
        IJsonSchemaValidator validator = new StreamingJsonSchemaValidatorFactory(
                registry,
                new StreamingJsonSchemaValidatorOptions { MaxSchemaDepth = 200, MaxSchemaDocumentDepth = 400 })
            .GetOrCreate(CreateJsonRegistrySchema(CreateNestedJsonSchema(Depth)));

        validator.Validate(CreateNestedJsonPayload(Depth, "1"), 1);
        validator.ValidateRules(CreateNestedJsonPayload(Depth, "1"), 1, failFast: false);

        await Assert.That(() => validator.Validate(CreateNestedJsonPayload(Depth, "\"text\""), 1))
            .Throws<JsonSchemaValidationException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task JsonSchemaValidatorFactory_RejectsNonPositiveDocumentDepth(int depth)
    {
        using var registry = new MockSchemaRegistryClient();
        var options = new StreamingJsonSchemaValidatorOptions { MaxSchemaDocumentDepth = depth };

        ArgumentOutOfRangeException? exception = await Assert.That(
            () => new StreamingJsonSchemaValidatorFactory(registry, options)).Throws<ArgumentOutOfRangeException>();

        await Assert.That(exception!.Message).Contains(nameof(options.MaxSchemaDocumentDepth));
    }

    [Test]
    public async Task JsonSchemaSerializer_SelectsAndValidatesDeepSchemaById()
    {
        string schemaText = CreateNestedJsonSchema(DeepObjectCount);
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("deep-schemas-value", CreateJsonRegistrySchema(schemaText));
        await using var serializer = new JsonSchemaRegistrySerializer<JsonElement>(
            registry,
            schemaText,
            jsonOptions: null,
            new JsonSchemaValidationOptions
            {
                ValidatorFactory = new StreamingJsonSchemaValidatorFactory(registry),
                Mode = JsonSchemaValidationMode.Serialize
            },
            new JsonSchemaSerializerConfig { AutoRegisterSchemas = false, UseSchemaId = schemaId });
        using var valid = JsonDocument.Parse(
            CreateNestedJsonPayload(DeepObjectCount, "1"),
            new JsonDocumentOptions { MaxDepth = 128 });
        using var invalid = JsonDocument.Parse(
            CreateNestedJsonPayload(DeepObjectCount, "\"text\""),
            new JsonDocumentOptions { MaxDepth = 128 });

        ResolvedSchemaContext resolved = await serializer.PrepareAsync(s_context.Topic, valid.RootElement);
        var buffer = new ArrayBufferWriter<byte>();
        serializer.Serialize(valid.RootElement, ref buffer, s_context);

        await Assert.That(resolved.SchemaId).IsEqualTo(schemaId);
        await Assert.That(buffer.WrittenCount).IsGreaterThan(5);
        await Assert.That(() =>
            {
                var invalidBuffer = new ArrayBufferWriter<byte>();
                serializer.Serialize(invalid.RootElement, ref invalidBuffer, s_context);
            })
            .Throws<JsonSchemaValidationException>();
    }

    [Test]
    public async Task JsonSchemaSerializer_RejectsDeepSchemaAboveConfiguredDepth()
    {
        string schemaText = CreateNestedJsonSchema(DeepObjectCount);
        using var registry = new MockSchemaRegistryClient();
        int schemaId = await registry.RegisterSchemaAsync("deep-schemas-value", CreateJsonRegistrySchema(schemaText));
        await using var serializer = new JsonSchemaRegistrySerializer<JsonElement>(
            registry,
            schemaText,
            jsonOptions: null,
            new JsonSchemaSerializerConfig { AutoRegisterSchemas = false, UseSchemaId = schemaId, MaxSchemaDocumentDepth = 64 });
        var value = JsonElement.Parse("{}");

        await Assert.That(async () => await serializer.PrepareAsync(s_context.Topic, value))
            .Throws<JsonException>();
    }

    [Test]
    public async Task JsonSchemaSerializer_RejectsNonPositiveMaxSchemaDocumentDepth()
    {
        using var registry = new MockSchemaRegistryClient();

        await Assert.That(() => new JsonSchemaRegistrySerializer<JsonElement>(
                registry,
                "{}",
                jsonOptions: null,
                new JsonSchemaSerializerConfig { MaxSchemaDocumentDepth = 0 }))
            .Throws<ArgumentOutOfRangeException>();
    }

    private static string CreateNestedAvroRecordSchema(int depth)
    {
        string type = "\"int\"";
        for (int level = depth - 1; level >= 0; level--)
        {
            type = $$"""{"type":"record","name":"Level{{level}}","namespace":"deep","fields":[{"name":"child","type":{{type}}}]}""";
        }

        return type;
    }

    private static string CreateDeepPocoWriterSchema()
    {
        return $$"""
            {"type":"record","name":"PocoWireRecord","namespace":"Dekaf.Tests","fields":[
              {"name":"id","type":"int"},
              {"name":"name","type":"string"},
              {"name":"deep","type":{{CreateNestedAvroRecordSchema(DeepRecordCount)}}}
            ]}
            """;
    }

    private static string CreateNestedJsonSchema(int depth)
    {
        string schema = """{"type":"integer"}""";
        for (int level = 0; level < depth; level++)
        {
            schema = $$"""{"type":"object","properties":{"child":{{schema}}},"required":["child"]}""";
        }

        return schema;
    }

    private static byte[] CreateNestedJsonPayload(int depth, string leaf)
    {
        var builder = new StringBuilder();
        for (int level = 0; level < depth; level++)
        {
            builder.Append("{\"child\":");
        }

        builder.Append(leaf);
        builder.Append('}', depth);
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static GenericRecord CreateNestedRecord(Avro.RecordSchema schema, int leaf)
    {
        var record = new GenericRecord(schema);
        AvroSchema childSchema = schema.Fields[0].Schema;
        record.Add("child", childSchema is Avro.RecordSchema childRecord ? CreateNestedRecord(childRecord, leaf) : leaf);
        return record;
    }

    private static int CountNestedRecords(AvroSchema schema)
    {
        int count = 0;
        while (schema is Avro.RecordSchema record)
        {
            count++;
            schema = record.Fields[0].Schema;
        }

        return count;
    }

    private static RegistrySchema CreateAvroRegistrySchema(string json)
    {
        return new RegistrySchema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = json
        };
    }

    private static RegistrySchema CreateJsonRegistrySchema(string json)
    {
        return new RegistrySchema
        {
            SchemaType = SchemaType.Json,
            SchemaString = json
        };
    }

    private static Exception CaptureException(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new InvalidOperationException("Expected the parse to fail.");
    }
}
