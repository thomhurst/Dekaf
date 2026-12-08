using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avro.Generic;
using Avro.IO;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Kms.AliCloud;
using Dekaf.Serialization;
using AvroSchema = Avro.Schema;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed partial class SchemaRegistryCsfleRuleTests
{
    private static readonly byte[] s_kekMaterial =
    [
        0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27,
        0x28, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2E, 0x2F,
        0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37,
        0x38, 0x39, 0x3A, 0x3B, 0x3C, 0x3D, 0x3E, 0x3F
    ];

    private static readonly byte[] s_tokenValue = [1, 2, 3, 4];
    private static readonly string[] s_aliasValues = ["alpha", "beta"];

    [Test]
    public async Task TransformSerializedPayload_AesGcm_EncryptsWithRegisteredDekAndDecrypts()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule());
        byte[] payload = "plain payload"u8.ToArray();

        ReadOnlyMemory<byte> encrypted1 = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> encrypted2 = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted1, context);

        await Assert.That(encrypted1.ToArray()).IsNotEquivalentTo(payload);
        await Assert.That(encrypted1.ToArray()).IsNotEquivalentTo(encrypted2.ToArray());
        await Assert.That(encrypted1.Span.StartsWith("DKFLE1"u8)).IsFalse();
        await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
        await Assert.That(client.RegisterDekCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task TransformSerializedPayload_AesGcm_IsCompatibleWithPlatformImplementation()
    {
        byte[] key = Enumerable.Range(0, 32).Select(static value => (byte)value).ToArray();
        FakeDekRegistryClient client = CreateDekClient();
        client.AddDek(new Dek
        {
            KekName = "payments-kek",
            Subject = "orders-value",
            Version = 1,
            Algorithm = DekAlgorithm.Aes256Gcm,
            KeyMaterial = Convert.ToBase64String(key)
        });
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule());
        byte[] payload = "platform-compatible payload"u8.ToArray();

        byte[] encrypted = handler.TransformSerializedPayload(payload, context).ToArray();
        byte[] platformPlaintext = new byte[payload.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(
                encrypted.AsSpan(0, 12),
                encrypted.AsSpan(12, payload.Length),
                encrypted.AsSpan(12 + payload.Length, 16),
                platformPlaintext);
        }

        byte[] platformCiphertext = new byte[12 + payload.Length + 16];
        RandomNumberGenerator.Fill(platformCiphertext.AsSpan(0, 12));
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(
                platformCiphertext.AsSpan(0, 12),
                payload,
                platformCiphertext.AsSpan(12, payload.Length),
                platformCiphertext.AsSpan(12 + payload.Length, 16));
        }

        ReadOnlyMemory<byte> handlerPlaintext = handler.TransformDeserializedPayload(platformCiphertext, context);

        await Assert.That(platformPlaintext).IsEquivalentTo(payload);
        await Assert.That(handlerPlaintext.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task TransformSerializedPayload_TaggedJsonField_EncryptsOnlyTaggedString()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        Schema schema = CreateTaggedSchema(rule);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        byte[] payload = """{"name":"Ada","ssn":"123-45-6789"}"""u8.ToArray();

        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted, context);

        using var encryptedJson = JsonDocument.Parse(encrypted);
        JsonElement root = encryptedJson.RootElement;
        string? encryptedSsn = root.GetProperty("ssn").GetString();
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("Ada");
        await Assert.That(encryptedSsn).DoesNotStartWith("__dekaf_csfle:");
        await Assert.That(encryptedSsn).DoesNotContain("123-45-6789");
        await Assert.That(Convert.FromBase64String(encryptedSsn!).Length).IsGreaterThan(0);
        await Assert.That(Encoding.UTF8.GetString(decrypted.Span)).IsEqualTo(Encoding.UTF8.GetString(payload));
    }

    [Test]
    public async Task TransformSerializedPayload_TaggedJsonField_PreservesNull()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        Schema schema = CreateTaggedSchema(rule);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        byte[] payload = """{"name":"Ada","ssn":null}"""u8.ToArray();

        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted, context);

        using var encryptedJson = JsonDocument.Parse(encrypted);
        await Assert.That(encryptedJson.RootElement.GetProperty("ssn").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(Encoding.UTF8.GetString(decrypted.Span)).IsEqualTo(Encoding.UTF8.GetString(payload));
    }

    [Test]
    public async Task AvroSerializer_TaggedFields_EncryptsSelectedValuesAndRoundTrips()
    {
        const string SchemaText = """
            {
                "type": "record",
                "name": "Payment",
                "namespace": "test",
                "fields": [
                    { "name": "id", "type": "int" },
                    { "name": "name", "type": "string" },
                    { "name": "status", "type": { "type": "enum", "name": "Status", "symbols": ["OPEN", "CLOSED"] } },
                    { "name": "token", "type": { "type": "fixed", "name": "Token", "size": 4 } },
                    { "name": "created", "type": { "type": "long", "logicalType": "timestamp-millis" } },
                    { "name": "ssn", "type": ["null", "string"], "confluent:tags": ["PII"] },
                    { "name": "account", "type": "bytes" },
                    { "name": "aliases", "type": { "type": "array", "items": "string" }, "confluent:tags": ["PII"] },
                    { "name": "secrets", "type": { "type": "map", "values": "bytes" }, "confluent:tags": ["PII"] },
                    {
                        "name": "profile",
                        "type": {
                            "type": "record",
                            "name": "Profile",
                            "fields": [
                                { "name": "display", "type": "string" },
                                { "name": "secret", "type": "string", "confluent:tags": ["PII"] }
                            ]
                        }
                    },
                    {
                        "name": "amount",
                        "type": { "type": "bytes", "logicalType": "decimal", "precision": 20, "scale": 2 },
                        "confluent:tags": ["PII"]
                    }
                ]
            }
            """;
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var registeredSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["test.Payment.account"] =
                        new HashSet<string>(StringComparer.Ordinal) { "PII" }.ToFrozenSet(StringComparer.Ordinal)
                }
            },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        _ = await client.RegisterSchemaAsync("payments-value", registeredSchema);
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)]);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AutoRegisterSchemas = false, RuleExecutor = executor });
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            client,
            new AvroDeserializerConfig { RuleExecutor = executor });
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(avroSchema);
        record.Add("id", 42);
        record.Add("name", "Ada");
        record.Add("status", new GenericEnum((Avro.EnumSchema)avroSchema["status"].Schema, "OPEN"));
        record.Add("token", new GenericFixed((Avro.FixedSchema)avroSchema["token"].Schema, s_tokenValue));
        var created = new DateTime(2026, 8, 17, 12, 0, 0, DateTimeKind.Utc);
        record.Add("created", created);
        record.Add("ssn", "123-45-6789");
        record.Add("account", "account-123"u8.ToArray());
        record.Add("aliases", s_aliasValues);
        record.Add("secrets", new Dictionary<string, object>
        {
            ["primary"] = "map-secret"u8.ToArray()
        });
        var profileSchema = (Avro.RecordSchema)avroSchema["profile"].Schema;
        var profile = new GenericRecord(profileSchema);
        profile.Add("display", "public-profile");
        profile.Add("secret", "nested-secret");
        record.Add("profile", profile);
        var amount = new Avro.AvroDecimal(new System.Numerics.BigInteger(123_45), 2);
        record.Add("amount", amount);
        var buffer = new ArrayBufferWriter<byte>();
        var serializationContext = new SerializationContext
        {
            Topic = "payments",
            Component = SerializationComponent.Value
        };

        serializer.Serialize(record, ref buffer, serializationContext);

        await Assert.That(buffer.WrittenSpan.IndexOf("123-45-6789"u8)).IsEqualTo(-1);
        await Assert.That(buffer.WrittenSpan.IndexOf("account-123"u8)).IsEqualTo(-1);
        await Assert.That(buffer.WrittenSpan.IndexOf("alpha"u8)).IsEqualTo(-1);
        await Assert.That(buffer.WrittenSpan.IndexOf("beta"u8)).IsEqualTo(-1);
        await Assert.That(buffer.WrittenSpan.IndexOf("map-secret"u8)).IsEqualTo(-1);
        await Assert.That(buffer.WrittenSpan.IndexOf("nested-secret"u8)).IsEqualTo(-1);
        await Assert.That(buffer.WrittenSpan.IndexOf("Ada"u8)).IsGreaterThanOrEqualTo(0);
        await Assert.That(buffer.WrittenSpan.IndexOf("public-profile"u8)).IsGreaterThanOrEqualTo(0);
        using var encryptedPayload = new MemoryStream(buffer.WrittenMemory[5..].ToArray());
        GenericRecord encryptedRecord = new GenericDatumReader<GenericRecord>(avroSchema, avroSchema)
            .Read(new GenericRecord(avroSchema), new BinaryDecoder(encryptedPayload));
        await Assert.That((int)encryptedRecord["id"]!).IsEqualTo(42);
        await Assert.That((string)encryptedRecord["name"]!).IsEqualTo("Ada");
        await Assert.That((string)encryptedRecord["ssn"]!).IsNotEqualTo("123-45-6789");
        await Assert.That((byte[])encryptedRecord["account"]!).IsNotEquivalentTo("account-123"u8.ToArray());
        await Assert.That((object[])encryptedRecord["aliases"]!).IsNotEquivalentTo(s_aliasValues);
        var encryptedSecrets = (Dictionary<string, object>)encryptedRecord["secrets"]!;
        await Assert.That((byte[])encryptedSecrets["primary"]).IsNotEquivalentTo("map-secret"u8.ToArray());
        var encryptedProfile = (GenericRecord)encryptedRecord["profile"]!;
        await Assert.That((string)encryptedProfile["secret"]!).IsNotEqualTo("nested-secret");
        await Assert.That((Avro.AvroDecimal)encryptedRecord["amount"]!).IsNotEqualTo(amount);

        GenericRecord roundTripped = deserializer.Deserialize(buffer.WrittenMemory, serializationContext);
        await Assert.That((int)roundTripped["id"]!).IsEqualTo(42);
        await Assert.That((string)roundTripped["name"]!).IsEqualTo("Ada");
        await Assert.That(((GenericEnum)roundTripped["status"]!).Value).IsEqualTo("OPEN");
        await Assert.That(((GenericFixed)roundTripped["token"]!).Value).IsEquivalentTo(s_tokenValue);
        await Assert.That((DateTime)roundTripped["created"]!).IsEqualTo(created);
        await Assert.That((string)roundTripped["ssn"]!).IsEqualTo("123-45-6789");
        await Assert.That((byte[])roundTripped["account"]!).IsEquivalentTo("account-123"u8.ToArray());
        await Assert.That((object[])roundTripped["aliases"]!).IsEquivalentTo(s_aliasValues);
        var roundTrippedSecrets = (Dictionary<string, object>)roundTripped["secrets"]!;
        await Assert.That((byte[])roundTrippedSecrets["primary"]).IsEquivalentTo("map-secret"u8.ToArray());
        var roundTrippedProfile = (GenericRecord)roundTripped["profile"]!;
        await Assert.That((string)roundTrippedProfile["display"]!).IsEqualTo("public-profile");
        await Assert.That((string)roundTrippedProfile["secret"]!).IsEqualTo("nested-secret");
        await Assert.That((Avro.AvroDecimal)roundTripped["amount"]!).IsEqualTo(amount);
    }

    [Test]
    public async Task AvroSerializer_CallerOwnedTags_RequiresMetadataEntryReplacement()
    {
        const string SchemaText = """
            {
                "type": "record",
                "name": "MutablePayment",
                "namespace": "test",
                "fields": [
                    { "name": "secret", "type": "string", "confluent:tags": ["PII"] },
                    { "name": "account", "type": "string" }
                ]
            }
        """;
        var ruleTags = new HashSet<string>(StringComparer.Ordinal) { "PII" };
        var metadataTags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["test.MutablePayment.account"] = new HashSet<string>(StringComparer.Ordinal) { "ACCOUNT" }
        };
        SchemaRule rule = CreateRule(tags: ruleTags);
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            Metadata = new SchemaMetadata
            {
                Tags = metadataTags
            },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        FakeDekRegistryClient client = CreateDekClient();
        _ = await client.RegisterSchemaAsync("mutable-payments-value", schema);
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)]);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AutoRegisterSchemas = false, RuleExecutor = executor });
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(avroSchema);
        record.Add("secret", "secret-value");
        record.Add("account", "account-value");
        var context = new SerializationContext
        {
            Topic = "mutable-payments",
            Component = SerializationComponent.Value
        };
        var first = new ArrayBufferWriter<byte>();

        await Assert.That(() => Serialize(first))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("cannot be mutated in place");

        ReplaceMetadataTags("ACCOUNT");
        serializer.Serialize(record, ref first, context);
        ReplaceMetadataTags("PII");
        var second = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref second, context);
        ruleTags.Clear();
        ruleTags.Add("PUBLIC");

        await Assert.That(() => Serialize(new ArrayBufferWriter<byte>()))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("did not match");

        ReplaceMetadataTags("PUBLIC");
        var third = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref third, context);
        metadataTags.Remove("test.MutablePayment.account");

        await Assert.That(() => Serialize(new ArrayBufferWriter<byte>()))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("did not match");

        ReplaceMetadataTags("PUBLIC");
        var fourth = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref fourth, context);

        await Assert.That(first.WrittenSpan.IndexOf("secret-value"u8)).IsEqualTo(-1);
        await Assert.That(first.WrittenSpan.IndexOf("account-value"u8)).IsGreaterThanOrEqualTo(0);
        await Assert.That(second.WrittenSpan.IndexOf("secret-value"u8)).IsEqualTo(-1);
        await Assert.That(second.WrittenSpan.IndexOf("account-value"u8)).IsEqualTo(-1);
        await Assert.That(third.WrittenSpan.IndexOf("secret-value"u8)).IsGreaterThanOrEqualTo(0);
        await Assert.That(third.WrittenSpan.IndexOf("account-value"u8)).IsEqualTo(-1);
        await Assert.That(fourth.WrittenSpan.IndexOf("secret-value"u8)).IsGreaterThanOrEqualTo(0);
        await Assert.That(fourth.WrittenSpan.IndexOf("account-value"u8)).IsEqualTo(-1);

        void Serialize(ArrayBufferWriter<byte> destination)
        {
            serializer.Serialize(record, ref destination, context);
        }

        void ReplaceMetadataTags(string tag)
        {
            metadataTags.Remove("test.MutablePayment.account");
            metadataTags.Add(
                "test.MutablePayment.account",
                new HashSet<string>(StringComparer.Ordinal) { tag }.ToFrozenSet(StringComparer.Ordinal));
        }
    }

    [Test]
    public async Task AvroSerializer_CallerOwnedTags_RefreshesTargetsInsideEmptyCollections()
    {
        const string SchemaText = """
            {
                "type": "record",
                "name": "OptionalSecrets",
                "namespace": "test",
                "fields": [{
                    "name": "items",
                    "type": {
                        "type": "array",
                        "items": {
                            "type": "record",
                            "name": "SecretItem",
                            "fields": [
                                { "name": "secret", "type": "string", "confluent:tags": ["PII"] }
                            ]
                        }
                    }
                }]
            }
            """;
        var ruleTags = new HashSet<string>(StringComparer.Ordinal) { "PUBLIC" };
        var metadataTags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["test.SecretItem.secret"] = new HashSet<string>(StringComparer.Ordinal) { "ACCOUNT" }
        };
        SchemaRule rule = CreateRule(tags: ruleTags);
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            Metadata = new SchemaMetadata
            {
                Tags = metadataTags
            },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        FakeDekRegistryClient client = CreateDekClient();
        _ = await client.RegisterSchemaAsync("optional-secrets-value", schema);
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)]);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AutoRegisterSchemas = false, RuleExecutor = executor });
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(avroSchema);
        record.Add("items", Array.Empty<object>());
        var context = new SerializationContext
        {
            Topic = "optional-secrets",
            Component = SerializationComponent.Value
        };

        await Assert.That(Serialize)
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("cannot be mutated in place");

        metadataTags.Remove("test.SecretItem.secret");
        metadataTags.Add(
            "test.SecretItem.secret",
            new HashSet<string>(StringComparer.Ordinal) { "ACCOUNT" }.ToFrozenSet(StringComparer.Ordinal));
        await Assert.That(Serialize)
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("did not match");

        ruleTags.Clear();
        ruleTags.Add("PII");
        Serialize();

        ruleTags.Clear();
        ruleTags.Add("PUBLIC");
        await Assert.That(Serialize)
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("did not match");

        metadataTags.Remove("test.SecretItem.secret");
        metadataTags.Add(
            "test.SecretItem.secret",
            new HashSet<string>(StringComparer.Ordinal) { "PUBLIC" }.ToFrozenSet(StringComparer.Ordinal));
        Serialize();

        metadataTags.Remove("test.SecretItem.secret");
        metadataTags.Add(
            "test.SecretItem.secret",
            new HashSet<string>(StringComparer.Ordinal) { "ACCOUNT" }.ToFrozenSet(StringComparer.Ordinal));
        await Assert.That(Serialize)
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("did not match");

        void Serialize()
        {
            var destination = new ArrayBufferWriter<byte>();
            serializer.Serialize(record, ref destination, context);
        }
    }

    [Test]
    public async Task AvroSerializer_UseLatestVersion_UsesRegisteredInlineTags()
    {
        const string PayloadSchemaText = """
            {"type":"record","name":"LatestTaggedPayment","namespace":"test","fields":[
                {"name":"secret","type":"string"}
            ]}
            """;
        const string RegisteredSchemaText = """
            {"type":"record","name":"LatestTaggedPayment","namespace":"test","fields":[
                {"name":"secret","type":"string","confluent:tags":["PII"]}
            ]}
            """;
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        _ = await client.RegisterSchemaAsync("latest-tagged-payments-value", new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = RegisteredSchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        });
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)]);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { UseLatestVersion = true, RuleExecutor = executor });
        var payloadSchema = (Avro.RecordSchema)AvroSchema.Parse(PayloadSchemaText);
        var record = new GenericRecord(payloadSchema);
        record.Add("secret", "latest-secret");
        await serializer.WarmupAsync("latest-tagged-payments", record);
        var output = new ArrayBufferWriter<byte>();

        serializer.Serialize(record, ref output, new SerializationContext
        {
            Topic = "latest-tagged-payments",
            Component = SerializationComponent.Value
        });

        await Assert.That(output.WrittenSpan.IndexOf("latest-secret"u8)).IsEqualTo(-1);
    }

    [Test]
    public async Task AvroSerializerAndDeserializer_ReleaseFinalOversizedTaggedOutputs()
    {
        const int MaxRetainedBufferSize = 1024 * 1024;
        const string SchemaText = """
            {"type":"record","name":"OversizedPayment","namespace":"test","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        _ = await client.RegisterSchemaAsync("oversized-payments-value", new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        });
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)]);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AutoRegisterSchemas = false, RuleExecutor = executor });
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            client,
            new AvroDeserializerConfig { RuleExecutor = executor });
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(avroSchema);
        record.Add("secret", new byte[MaxRetainedBufferSize + 1]);
        var context = new SerializationContext
        {
            Topic = "oversized-payments",
            Component = SerializationComponent.Value
        };
        var output = new ArrayBufferWriter<byte>();

        serializer.Serialize(record, ref output, context);
        await Assert.That(GetAvroWorkspaceOutputs().Where(static buffer => buffer is not null).All(
            buffer => buffer!.Length <= MaxRetainedBufferSize)).IsTrue();

        GenericRecord roundTripped = deserializer.Deserialize(output.WrittenMemory, context);
        await Assert.That(((byte[])roundTripped["secret"]!).Length).IsEqualTo(MaxRetainedBufferSize + 1);
        await Assert.That(GetAvroWorkspaceOutputs().Where(static buffer => buffer is not null).All(
            buffer => buffer!.Length <= MaxRetainedBufferSize)).IsTrue();
    }

    [Test]
    public async Task AvroSerializer_ReentrantSuccessAction_PreservesOuterTaggedOutput()
    {
        const string SchemaText = """
            {"type":"record","name":"ReentrantPayment","namespace":"test","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        FakeDekRegistryClient client = CreateDekClient();
        var rule = new SchemaRule
        {
            Name = "encryptPii",
            Kind = SchemaRuleKind.Transform,
            Mode = SchemaRuleMode.WriteRead,
            Type = SchemaRegistryCsfleRuleHandler.EncryptRuleType,
            Tags = new HashSet<string>(StringComparer.Ordinal) { "PII" },
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = "payments-kek"
            },
            OnSuccess = ReentrantSerializeAction.ActionType
        };
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        _ = await client.RegisterSchemaAsync("outer-reentrant-value", schema);
        _ = await client.RegisterSchemaAsync("inner-reentrant-value", schema);
        var action = new ReentrantSerializeAction("outer-reentrant");
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)], [action]);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AutoRegisterSchemas = false, RuleExecutor = executor });
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            client,
            new AvroDeserializerConfig { RuleExecutor = executor });
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        byte[] outerSecret = Enumerable.Range(0, 64).Select(static value => (byte)value).ToArray();
        var outerRecord = new GenericRecord(avroSchema);
        outerRecord.Add("secret", outerSecret);
        byte[] innerSecret = new byte[] { 0xA5, 0x5A };
        var innerRecord = new GenericRecord(avroSchema);
        innerRecord.Add("secret", innerSecret);
        var outerContext = new SerializationContext
        {
            Topic = "outer-reentrant",
            Component = SerializationComponent.Value
        };
        var innerContext = new SerializationContext
        {
            Topic = "inner-reentrant",
            Component = SerializationComponent.Value
        };
        var outerOutput = new ArrayBufferWriter<byte>();
        var innerOutput = new ArrayBufferWriter<byte>();
        action.Callback = () => serializer.Serialize(innerRecord, ref innerOutput, innerContext);

        serializer.Serialize(outerRecord, ref outerOutput, outerContext);

        GenericRecord outerRoundTrip = deserializer.Deserialize(outerOutput.WrittenMemory, outerContext);
        GenericRecord innerRoundTrip = deserializer.Deserialize(innerOutput.WrittenMemory, innerContext);
        await Assert.That((byte[])outerRoundTrip["secret"]!).IsEquivalentTo(outerSecret);
        await Assert.That((byte[])innerRoundTrip["secret"]!).IsEquivalentTo(innerSecret);
    }

    [Test]
    // Asserts a returned >1 MiB ArrayPool<byte>.Shared buffer stays cleared; any concurrent test
    // renting a buffer of that size can reuse and overwrite it.
    [NotInParallel]
    public async Task AvroTaggedEncryption_ReturnsOversizedFieldBufferAfterWalkerCopiesIt()
    {
        const int MaxRetainedBufferSize = 1024 * 1024;
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var transformer = new CapturingTaggedFieldTransformer();
        Schema schema = CreateRuleSchema(rule);
        var payloadContext = new SchemaRegistryRuleContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            SchemaId = 12,
            Subject = "orders-value",
            Schema = schema,
            PayloadFormat = SchemaRegistryPayloadFormat.Avro,
            TaggedFieldTransformer = transformer
        };
        var context = new SchemaRegistryRuleHandlerContext
        {
            PayloadContext = payloadContext,
            Rule = rule,
            Direction = SchemaRegistryRuleDirection.Write
        };
        byte[] payload = new byte[MaxRetainedBufferSize + 1];
        payload.AsSpan().Fill(0xA5);

        ReadOnlyMemory<byte> transformed = handler.TransformSerializedPayload(payload, context);

        await Assert.That(transformer.CapturedOutput).IsNotNull();
        await Assert.That(transformer.CapturedOutput!.AsSpan().IndexOfAnyExcept((byte)0)).IsEqualTo(-1);
        await Assert.That(transformed.Span.IndexOfAnyExcept((byte)0)).IsNotEqualTo(-1);
    }

    [Test]
    public async Task AvroTaggedTransformer_ConcurrentTagGain_NeverWritesPlaintext()
    {
        const string SchemaText = """
            {"type":"record","name":"ConcurrentTagGain","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        var ruleTags = new HashSet<string>(StringComparer.Ordinal) { "PUBLIC" };
        SchemaRule rule = CreateRule(tags: ruleTags);
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        byte[] payload = WriteAvroRecord(avroSchema, [1]);
        byte[] replacement = [2];

        await Assert.That(() => Transform()).Throws<SchemaRegistryRuleException>();
        ruleTags.Clear();
        ruleTags.Add("PII");
        int failures = 0;

        Parallel.For(0, 10_000, _ =>
        {
            try
            {
                ReadOnlyMemory<byte> transformed = Transform();
                if (!ReadAvroBytes(avroSchema, transformed).AsSpan().SequenceEqual(replacement))
                {
                    Interlocked.Increment(ref failures);
                }
            }
            catch (SchemaRegistryRuleException)
            {
                Interlocked.Increment(ref failures);
            }
        });

        await Assert.That(failures).IsEqualTo(0);

        ReadOnlyMemory<byte> Transform()
        {
            return transformer.Transform(
                payload,
                context,
                replacement,
                static (_, _, replacement) => replacement);
        }
    }

    [Test]
    [Timeout(5_000)]
    public async Task AvroTaggedTransformer_HugeZeroWidthArrayBlock_CompletesWithoutScanningItems(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const string SchemaText = """
            {"type":"record","name":"ArrayPayload","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]},
                {"name":"items","type":{"type":"array","items":"null"}}
            ]}
            """;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule], HasFixedRuleCollections = true }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);
        byte[] payload = WriteCollectionPayload([1], long.MaxValue);
        byte[] expected = WriteCollectionPayload([2], long.MaxValue);

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            payload,
            CreateHandlerContext(rule, schema),
            new byte[] { 2 },
            static (_, _, replacement) => replacement);

        await Assert.That(transformed.Span.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    [Timeout(5_000)]
    public async Task AvroTaggedTransformer_ZeroWidthArrayBeforeLargeField_SkipsEveryRemainingItem(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const string SchemaText = """
            {"type":"record","name":"TrailingArrayPayload","fields":[
                {"name":"items","type":{"type":"array","items":"null"}},
                {"name":"secret","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        const int ItemCount = 1_000_000;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule], HasFixedRuleCollections = true }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);
        byte[] trailingSecret = new byte[ItemCount + 1];
        byte[] payload = WriteZeroWidthArrayThenSecret(ItemCount, trailingSecret);
        byte[] expected = WriteZeroWidthArrayThenSecret(ItemCount, [2]);

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            payload,
            CreateHandlerContext(rule, schema),
            new byte[] { 2 },
            static (_, _, replacement) => replacement);

        await Assert.That(transformed.Span.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    [Timeout(5_000)]
    public async Task AvroTaggedTransformer_ImpossibleMapCount_FailsBeforeScanningEntries(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const string SchemaText = """
            {"type":"record","name":"MapPayload","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]},
                {"name":"items","type":{"type":"map","values":"null"}}
            ]}
            """;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule], HasFixedRuleCollections = true }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);

        await Assert.That(() => transformer.Transform(
                WriteCollectionPayload([1], long.MaxValue),
                CreateHandlerContext(rule, schema),
                new byte[] { 2 },
                static (_, _, replacement) => replacement))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("invalid Avro collection block");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AvroTaggedTransformer_NegativeCollectionBlock_TransformsValues(bool map)
    {
        const string ArraySchemaText = """
            {"type":"record","name":"NegativeArrayPayload","fields":[
                {"name":"items","type":{"type":"array","items":"bytes"},"confluent:tags":["PII"]}
            ]}
            """;
        const string MapSchemaText = """
            {"type":"record","name":"NegativeMapPayload","fields":[
                {"name":"items","type":{"type":"map","values":"bytes"},"confluent:tags":["PII"]}
            ]}
            """;
        string schemaText = map ? MapSchemaText : ArraySchemaText;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(schemaText);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = schemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule], HasFixedRuleCollections = true }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);
        byte[] payload = WriteBytesCollectionPayload(map, negativeCount: true, [1], [2]);
        byte[] expected = WriteBytesCollectionPayload(map, negativeCount: false, [3], [3]);

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            payload,
            CreateHandlerContext(rule, schema),
            new byte[] { 3 },
            static (_, _, replacement) => replacement);

        await Assert.That(transformed.Span.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AvroTaggedTransformer_InvalidNegativeCollectionBlock_Fails(
        bool map,
        bool truncatedSize)
    {
        const string ArraySchemaText = """
            {"type":"record","name":"InvalidNegativeArrayPayload","fields":[
                {"name":"items","type":{"type":"array","items":"bytes"},"confluent:tags":["PII"]}
            ]}
            """;
        const string MapSchemaText = """
            {"type":"record","name":"InvalidNegativeMapPayload","fields":[
                {"name":"items","type":{"type":"map","values":"bytes"},"confluent:tags":["PII"]}
            ]}
            """;
        string schemaText = map ? MapSchemaText : ArraySchemaText;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(schemaText);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = schemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule], HasFixedRuleCollections = true }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);
        byte[] payload = WriteInvalidNegativeCollectionBlock(truncatedSize);
        string expectedMessage = truncatedSize
            ? "ended inside a variable-length integer"
            : "invalid Avro collection block";

        await Assert.That(() => transformer.Transform(
                payload,
                CreateHandlerContext(rule, schema),
                new byte[] { 3 },
                static (_, _, replacement) => replacement))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining(expectedMessage);
    }

    [Test]
    public async Task AvroMetadataGlobMatcher_RespectsSegmentBoundaries()
    {
        var cases = new (string Pattern, string Value, bool Expected)[]
        {
            ("test.Profile.secret", "test.Profile.secret", true),
            ("test.*.secret", "test.Profile.secret", true),
            ("*.Profile.secret", "test.Profile.secret", true),
            ("test.Profile.*", "test.Profile.secret", true),
            ("BenchmarkRecord.s?n", "BenchmarkRecord.ssn", true),
            ("test?Profile.secret", "test.Profile.secret", false),
            ("test.Profile.secre?", "test.Profile.secret", true),
            ("test.*", "test.Profile.secret", false),
            ("test.**", "test.Profile.secret", true),
            ("**.secret", "test.Profile.secret", true),
            ("**.*", "test.Profile.secret", true),
            ("**.*.secret", "test.Profile.secret", true),
            ("**.*", "secret", false),
            ("other.**", "test.Profile.secret", false)
        };

        foreach ((string pattern, string value, bool expected) in cases)
        {
            await Assert.That(AvroTaggedFieldTransformer.GlobMatches(pattern, value))
                .IsEqualTo(expected);
        }
    }

    [Test]
    [Timeout(1_000)]
    public async Task AvroMetadataGlobMatcher_ManyWildcards_HasBoundedWork(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string pattern = string.Concat(Enumerable.Repeat("*a", 20)) + "b";

        await Assert.That(AvroTaggedFieldTransformer.GlobMatches(pattern, new string('a', 64))).IsFalse();
    }

    [Test]
    public async Task AvroTaggedTransformer_UntrackableCallerOwnedTags_FailsClosed()
    {
        const string SchemaText = """
            {"type":"record","name":"UntrackablePayload","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        SchemaRule rule = CreateRule(tags: new UntrackableTagSet("PII"));
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);

        await Assert.That(() => transformer.Transform(
                WriteAvroRecord(avroSchema, [1]),
                CreateHandlerContext(rule, schema),
                new byte[] { 2 },
                static (_, _, replacement) => replacement))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("cannot be tracked for mutation");
    }

    [Test]
    public async Task AvroTaggedTransformer_PreviousOutputAsInput_DoesNotCorruptPayload()
    {
        const string SchemaText = """
            {"type":"record","name":"AliasPayload","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet
            {
                DomainRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);
        SchemaRegistryRuleHandlerContext handlerContext = CreateHandlerContext(rule, schema);
        byte[] payload = WriteAvroRecord(avroSchema, "initial"u8.ToArray());

        ReadOnlyMemory<byte> first = transformer.Transform(
            payload,
            handlerContext,
            "first"u8.ToArray(),
            static (_, _, replacement) => replacement);
        ReadOnlyMemory<byte> second = transformer.Transform(
            first,
            handlerContext,
            "second"u8.ToArray(),
            static (_, _, replacement) => replacement);
        byte[] result = ReadAvroBytes(avroSchema, second);

        await Assert.That(result).IsEquivalentTo("second"u8.ToArray());
    }

    [Test]
    public async Task AvroTaggedTransformer_OversizedOutputBuffer_IsReturnedAfterConsumerRelease()
    {
        const int MaxRetainedBufferSize = 1024 * 1024;
        const string SchemaText = """
            {"type":"record","name":"LargePayload","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet
            {
                DomainRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        var provider = new AvroTaggedFieldTransformerProvider();
        AvroTaggedFieldTransformer transformer = provider.Get(schema, avroSchema);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        ReadOnlyMemory<byte> transformed = transformer.Transform(
            WriteAvroRecord(avroSchema, [1]),
            context,
            new byte[MaxRetainedBufferSize + 1],
            static (_, _, replacement) => replacement);
        ReadOnlyMemory<byte> consumed = transformer.Transform(
            transformed,
            context,
            new byte[] { 2 },
            static (_, _, replacement) => replacement);
        await Assert.That(ReadAvroBytes(avroSchema, consumed)).IsEquivalentTo(new byte[] { 2 });
        AvroTaggedFieldTransformerProvider.ReleaseOversizedOutputs();
        byte[]?[] outputs = GetAvroWorkspaceOutputs();

        await Assert.That(outputs.Where(static output => output is not null).All(
            output => output!.Length <= MaxRetainedBufferSize)).IsTrue();
    }

    [Test]
    public async Task AvroTaggedTransformer_IgnoredFailurePreservesOversizedPriorPayload()
    {
        const int MaxRetainedBufferSize = 1024 * 1024;
        const string SchemaText = """
            {"type":"record","name":"RollbackPayload","fields":[
                {"name":"secret","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        var tags = new HashSet<string>(StringComparer.Ordinal) { "PII" };
        var expandRule = new SchemaRule
        {
            Name = "expand",
            Kind = SchemaRuleKind.Transform,
            Mode = SchemaRuleMode.Write,
            Type = "EXPAND",
            Tags = tags
        };
        var failingRule = new SchemaRule
        {
            Name = "fail",
            Kind = SchemaRuleKind.Transform,
            Mode = SchemaRuleMode.Write,
            Type = "FAIL",
            Tags = tags,
            OnFailure = "NONE"
        };
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet
            {
                DomainRules = [expandRule, failingRule],
                HasFixedRuleCollections = true
            }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);
        byte[] replacement = new byte[MaxRetainedBufferSize + 1];
        replacement.AsSpan().Fill(0xA5);
        var executor = new SchemaRegistryRuleExecutor(
        [
            new TestAvroTaggedRuleHandler("EXPAND", transformer, replacement),
            new TestAvroTaggedRuleHandler("FAIL", transformer, replacement: null)
        ]);

        try
        {
            ReadOnlyMemory<byte> transformed = executor.TransformSerializedPayload(
                WriteAvroRecord(avroSchema, [1]),
                CreateRuleContext(schema));

            await Assert.That(ReadAvroBytes(avroSchema, transformed).AsSpan().SequenceEqual(replacement)).IsTrue();
        }
        finally
        {
            AvroTaggedFieldTransformerProvider.ReleaseOversizedOutputs();
        }
    }

    [Test]
    public async Task AvroTaggedTransformer_OversizedTemporaryBuffer_IsNotRetained()
    {
        const int MaxRetainedBufferSize = 1024 * 1024;
        const string SchemaText = """
            {"type":"record","name":"LargeStringPayload","fields":[
                {"name":"secret","type":"string","confluent:tags":["PII"]}
            ]}
            """;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet
            {
                DomainRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);
        ReadOnlyMemory<byte> transformed = transformer.Transform(
            WriteAvroStringRecord(avroSchema, "initial"),
            CreateHandlerContext(rule, schema),
            new byte[MaxRetainedBufferSize + 1],
            static (_, _, replacement) => replacement);
        object workspace = typeof(AvroTaggedFieldTransformer)
            .GetField("s_threadWorkspace", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        byte[]? temporary = (byte[]?)workspace.GetType()
            .GetField("_temporary", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(workspace);

        await Assert.That(temporary).IsNull();
        GC.KeepAlive(transformed);
    }

    [Test]
    public async Task AvroTaggedTransformerProvider_ConcurrentSchemas_KeepCachePairAtomic()
    {
        const string FirstSchemaText = """
            {"type":"record","name":"First","fields":[
                {"name":"secret","type":"string","confluent:tags":["PII"]}
            ]}
            """;
        const string SecondSchemaText = """
            {"type":"record","name":"Second","fields":[
                {"name":"value","type":"bytes","confluent:tags":["PII"]}
            ]}
            """;
        var first = new Schema { SchemaType = SchemaType.Avro, SchemaString = FirstSchemaText };
        var second = new Schema { SchemaType = SchemaType.Avro, SchemaString = SecondSchemaText };
        var provider = new AvroTaggedFieldTransformerProvider();
        FieldInfo registrySchemaField = typeof(AvroTaggedFieldTransformer)
            .GetField("_registrySchema", BindingFlags.NonPublic | BindingFlags.Instance)!;
        int mismatches = 0;

        Parallel.For(0, 100_000, index =>
        {
            Schema expected = (index & 1) == 0 ? first : second;
            ISchemaRegistryTaggedFieldTransformer transformer = provider.Get(expected);
            var actual = (Schema)registrySchemaField.GetValue(transformer)!;
            if (!ReferenceEquals(expected, actual))
            {
                Interlocked.Increment(ref mismatches);
            }
        });

        await Assert.That(mismatches).IsEqualTo(0);
    }

    [Test]
    public async Task AvroTaggedTransformerProvider_AlternatingSchemas_DoesNotAllocate()
    {
        var first = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {"type":"record","name":"FirstAllocation","fields":[
                    {"name":"secret","type":"string","confluent:tags":["PII"]}
                ]}
                """
        };
        var second = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = """
                {"type":"record","name":"SecondAllocation","fields":[
                    {"name":"secret","type":"bytes","confluent:tags":["PII"]}
                ]}
                """
        };
        var provider = new AvroTaggedFieldTransformerProvider();
        var firstAvro = AvroSchema.Parse(first.SchemaString);
        var secondAvro = AvroSchema.Parse(second.SchemaString);
        _ = provider.Get(first, firstAvro);
        _ = provider.Get(second, secondAvro);
        // Cross the tiered-call-count threshold before the exact allocation window.
        for (int i = 0; i < 10_000; i++)
        {
            _ = (i & 1) == 0
                ? provider.Get(first, firstAvro)
                : provider.Get(second, secondAvro);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            _ = (i & 1) == 0
                ? provider.Get(first, firstAvro)
                : provider.Get(second, secondAvro);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task AvroTaggedTransformerProvider_UsesOwnerAliasesWithPayloadLayout()
    {
        const string PayloadSchemaText = """
            {"type":"record","name":"MigratedPayment","namespace":"test","fields":[
                {"name":"secret","type":"bytes"}
            ]}
            """;
        const string OwnerSchemaText = """
            {"type":"record","name":"MigratedPayment","namespace":"test","fields":[
                {"name":"prefix","type":"string","default":""},
                {"name":"renamed_secret","aliases":["secret"],"type":"bytes"}
            ]}
            """;
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var payloadSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = PayloadSchemaText
        };
        var ownerSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = OwnerSchemaText,
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["test.MigratedPayment.renamed_secret"] =
                        new HashSet<string>(StringComparer.Ordinal) { "PII" }
                }
            },
            RuleSet = new SchemaRuleSet
            {
                MigrationRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        var avroPayloadSchema = (Avro.RecordSchema)AvroSchema.Parse(PayloadSchemaText);
        ISchemaRegistryTaggedFieldTransformer transformer = new AvroTaggedFieldTransformerProvider().Get(payloadSchema, ownerSchema);

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            WriteAvroRecord(avroPayloadSchema, [1]),
            CreateHandlerContext(rule, ownerSchema),
            new byte[] { 2 },
            static (_, _, replacement) => replacement);

        await Assert.That(ReadAvroBytes(avroPayloadSchema, transformed)).IsEquivalentTo(new byte[] { 2 });
    }

    [Test]
    public async Task AvroTaggedTransformerProvider_UsesNamedAliasesInsideUnions()
    {
        const string PayloadSchemaText = """
            {"type":"record","name":"Envelope","namespace":"test","fields":[
                {"name":"value","type":["null",{
                    "type":"record","name":"OldValue","fields":[
                        {"name":"secret","type":"bytes"}
                    ]
                }]}
            ]}
            """;
        const string OwnerSchemaText = """
            {"type":"record","name":"Envelope","namespace":"test","fields":[
                {"name":"value","type":["null",{
                    "type":"record","name":"NewValue","aliases":["OldValue"],"fields":[
                        {"name":"secret","type":"bytes","confluent:tags":["PII"]}
                    ]
                }]}
            ]}
            """;
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var payloadSchema = new Schema { SchemaType = SchemaType.Avro, SchemaString = PayloadSchemaText };
        var ownerSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = OwnerSchemaText,
            RuleSet = new SchemaRuleSet
            {
                MigrationRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        ISchemaRegistryTaggedFieldTransformer transformer = new AvroTaggedFieldTransformerProvider().Get(payloadSchema, ownerSchema);

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            new byte[] { 2, 2, 1 },
            CreateHandlerContext(rule, ownerSchema),
            new byte[] { 2 },
            static (_, _, replacement) => replacement);

        await Assert.That(transformed.ToArray()).IsEquivalentTo(new byte[] { 2, 2, 2 });
    }

    [Test]
    public async Task AvroTaggedTransformerProvider_UsesOwnerNullableUnionForDirectPayloadRecord()
    {
        const string PayloadSchemaText = """
            {"type":"record","name":"NullableOwnerEnvelope","namespace":"test","fields":[
                {"name":"profile","type":{
                    "type":"record","name":"NullableOwnerProfile","fields":[
                        {"name":"secret","type":"bytes"}
                    ]
                }}
            ]}
            """;
        const string OwnerSchemaText = """
            {"type":"record","name":"NullableOwnerEnvelope","namespace":"test","fields":[
                {"name":"profile","type":["null",{
                    "type":"record","name":"NullableOwnerProfile","fields":[
                        {"name":"secret","type":"bytes","confluent:tags":["PII"]}
                    ]
                }]}
            ]}
            """;
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var payloadSchema = new Schema { SchemaType = SchemaType.Avro, SchemaString = PayloadSchemaText };
        var ownerSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = OwnerSchemaText,
            RuleSet = new SchemaRuleSet
            {
                MigrationRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        ISchemaRegistryTaggedFieldTransformer transformer = new AvroTaggedFieldTransformerProvider().Get(payloadSchema, ownerSchema);

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            new byte[] { 2, 1 },
            CreateHandlerContext(rule, ownerSchema),
            new byte[] { 2 },
            static (_, _, replacement) => replacement);

        await Assert.That(transformed.ToArray()).IsEquivalentTo(new byte[] { 2, 2 });
    }

    [Test]
    public async Task AvroTaggedTransformerProvider_UsesDirectOwnerForPayloadNullableUnion()
    {
        const string PayloadSchemaText = """
            {"type":"record","name":"DirectOwnerEnvelope","namespace":"test","fields":[
                {"name":"profile","type":["null",{
                    "type":"record","name":"DirectOwnerProfile","fields":[
                        {"name":"secret","type":"bytes"}
                    ]
                }]}
            ]}
            """;
        const string OwnerSchemaText = """
            {"type":"record","name":"DirectOwnerEnvelope","namespace":"test","fields":[
                {"name":"profile","type":{
                    "type":"record","name":"DirectOwnerProfile","fields":[
                        {"name":"secret","type":"bytes","confluent:tags":["PII"]}
                    ]
                }}
            ]}
            """;
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var payloadSchema = new Schema { SchemaType = SchemaType.Avro, SchemaString = PayloadSchemaText };
        var ownerSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = OwnerSchemaText,
            RuleSet = new SchemaRuleSet
            {
                MigrationRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        ISchemaRegistryTaggedFieldTransformer transformer = new AvroTaggedFieldTransformerProvider().Get(payloadSchema, ownerSchema);

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            new byte[] { 2, 2, 1 },
            CreateHandlerContext(rule, ownerSchema),
            new byte[] { 2 },
            static (_, _, replacement) => replacement);

        await Assert.That(transformed.ToArray()).IsEquivalentTo(new byte[] { 2, 2, 2 });
    }

    [Test]
    public async Task AvroTaggedTransformerProvider_SkipsReusedRecordAbsentFromOwnerSchema()
    {
        const string PayloadSchemaText = """
            {"type":"record","name":"SharedEnvelope","namespace":"test","fields":[
                {"name":"removed","type":{"type":"record","name":"SharedSecret","fields":[
                    {"name":"secret","type":"bytes"}
                ]}},
                {"name":"kept","type":"SharedSecret"}
            ]}
            """;
        const string OwnerSchemaText = """
            {"type":"record","name":"SharedEnvelope","namespace":"test","fields":[
                {"name":"kept","type":{"type":"record","name":"SharedSecret","fields":[
                    {"name":"secret","type":"bytes","confluent:tags":["PII"]}
                ]}}
            ]}
            """;
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var payloadSchema = new Schema { SchemaType = SchemaType.Avro, SchemaString = PayloadSchemaText };
        var ownerSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = OwnerSchemaText,
            RuleSet = new SchemaRuleSet
            {
                MigrationRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        ISchemaRegistryTaggedFieldTransformer transformer = new AvroTaggedFieldTransformerProvider().Get(payloadSchema, ownerSchema);
        var avroPayloadSchema = (Avro.RecordSchema)AvroSchema.Parse(PayloadSchemaText);
        var sharedSchema = (Avro.RecordSchema)avroPayloadSchema["removed"].Schema;
        var removed = new GenericRecord(sharedSchema);
        removed.Add("secret", new byte[] { 1 });
        var kept = new GenericRecord(sharedSchema);
        kept.Add("secret", new byte[] { 2 });
        var payload = new GenericRecord(avroPayloadSchema);
        payload.Add("removed", removed);
        payload.Add("kept", kept);
        using var encoded = new MemoryStream();
        var encoder = new BinaryEncoder(encoded);
        new GenericDatumWriter<GenericRecord>(avroPayloadSchema).Write(payload, encoder);
        encoder.Flush();

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            encoded.ToArray(),
            CreateHandlerContext(rule, ownerSchema),
            new byte[] { 9 },
            static (_, _, replacement) => replacement);
        using var decoded = new MemoryStream(transformed.ToArray());
        GenericRecord result = new GenericDatumReader<GenericRecord>(avroPayloadSchema, avroPayloadSchema)
            .Read(new GenericRecord(avroPayloadSchema), new BinaryDecoder(decoded));
        var transformedRemoved = (GenericRecord)result["removed"]!;
        var transformedKept = (GenericRecord)result["kept"]!;

        await Assert.That((byte[])transformedRemoved["secret"]!).IsEquivalentTo(new byte[] { 1 });
        await Assert.That((byte[])transformedKept["secret"]!).IsEquivalentTo(new byte[] { 9 });
    }

    [Test]
    public async Task AvroTaggedTransformerProvider_PreservesDistinctOwnersForReusedRecord()
    {
        const string PayloadSchemaText = """
            {"type":"record","name":"PairEnvelope","namespace":"test","fields":[
                {"name":"first","type":{"type":"record","name":"SharedSecret","fields":[
                    {"name":"secret","type":"bytes"}
                ]}},
                {"name":"second","type":"SharedSecret"}
            ]}
            """;
        const string OwnerSchemaText = """
            {"type":"record","name":"PairEnvelope","namespace":"test","fields":[
                {"name":"first","type":{"type":"record","name":"FirstSecret","aliases":["SharedSecret"],"fields":[
                    {"name":"secret","type":"bytes"}
                ]}},
                {"name":"second","type":{"type":"record","name":"SecondSecret","aliases":["SharedSecret"],"fields":[
                    {"name":"secret","type":"bytes","confluent:tags":["PII"]}
                ]}}
            ]}
            """;
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var payloadSchema = new Schema { SchemaType = SchemaType.Avro, SchemaString = PayloadSchemaText };
        var ownerSchema = new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = OwnerSchemaText,
            RuleSet = new SchemaRuleSet
            {
                MigrationRules = [rule],
                HasFixedRuleCollections = true
            }
        };
        ISchemaRegistryTaggedFieldTransformer transformer = new AvroTaggedFieldTransformerProvider().Get(payloadSchema, ownerSchema);
        var avroPayloadSchema = (Avro.RecordSchema)AvroSchema.Parse(PayloadSchemaText);
        var sharedSchema = (Avro.RecordSchema)avroPayloadSchema["first"].Schema;
        var first = new GenericRecord(sharedSchema);
        first.Add("secret", new byte[] { 1 });
        var second = new GenericRecord(sharedSchema);
        second.Add("secret", new byte[] { 2 });
        var payload = new GenericRecord(avroPayloadSchema);
        payload.Add("first", first);
        payload.Add("second", second);
        using var encoded = new MemoryStream();
        var encoder = new BinaryEncoder(encoded);
        new GenericDatumWriter<GenericRecord>(avroPayloadSchema).Write(payload, encoder);
        encoder.Flush();

        ReadOnlyMemory<byte> transformed = transformer.Transform(
            encoded.ToArray(),
            CreateHandlerContext(rule, ownerSchema),
            new byte[] { 9 },
            static (_, _, replacement) => replacement);
        using var decoded = new MemoryStream(transformed.ToArray());
        GenericRecord result = new GenericDatumReader<GenericRecord>(avroPayloadSchema, avroPayloadSchema)
            .Read(new GenericRecord(avroPayloadSchema), new BinaryDecoder(decoded));
        var transformedFirst = (GenericRecord)result["first"]!;
        var transformedSecond = (GenericRecord)result["second"]!;

        await Assert.That((byte[])transformedFirst["secret"]!).IsEquivalentTo(new byte[] { 1 });
        await Assert.That((byte[])transformedSecond["secret"]!).IsEquivalentTo(new byte[] { 9 });
    }

    [Test]
    public async Task AvroTaggedTransformer_TaggedNonEncryptablePrimitives_AreRejected()
    {
        var cases = new (string Type, string ExpectedType, byte[] Payload)[]
        {
            ("\"boolean\"", "Boolean", [1]),
            ("\"int\"", "Int", [2]),
            ("\"long\"", "Long", [2]),
            ("\"float\"", "Float", [0, 0, 128, 63]),
            ("\"double\"", "Double", [0, 0, 0, 0, 0, 0, 240, 63]),
            ("{\"type\":\"enum\",\"name\":\"Status\",\"symbols\":[\"OPEN\"]}", "Enumeration", [0])
        };
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });

        foreach ((string type, string expectedType, byte[] payload) in cases)
        {
            string schemaText = $$"""
                {"type":"record","name":"PrimitivePayload","fields":[
                    {"name":"secret","type":{{type}},"confluent:tags":["PII"]}
                ]}
                """;
            var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(schemaText);
            var schema = new Schema
            {
                SchemaType = SchemaType.Avro,
                SchemaString = schemaText,
                RuleSet = new SchemaRuleSet
                {
                    DomainRules = [rule],
                    HasFixedRuleCollections = true
                }
            };
            var transformer = AvroTaggedFieldTransformer.Get(avroSchema, schema);

            await Assert.That(() => transformer.Transform(
                    payload,
                    CreateHandlerContext(rule, schema),
                    Array.Empty<byte>(),
                    static (_, _, replacement) => replacement))
                .Throws<SchemaRegistryRuleException>()
                .WithMessageContaining($"tagged {expectedType} is unsupported");
        }
    }

    [Test]
    public async Task AvroDeserializer_UseLatestVersion_DecryptsWriterPayloadBeforeSchemaResolution()
    {
        const string WriterSchemaText = """
            {"type":"record","name":"VersionedPayment","namespace":"test","fields":[
                {"name":"secret","type":"string","confluent:tags":["PII"]}
            ]}
            """;
        const string ReaderSchemaText = """
            {"type":"record","name":"VersionedPayment","namespace":"test","fields":[
                {"name":"prefix","type":"string","default":""},
                {"name":"secret","type":"string","confluent:tags":["PII"]}
            ]}
            """;
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRule writerRule = CreateRule(
            mode: SchemaRuleMode.Write,
            tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        SchemaRule readerRule = CreateRule(
            mode: SchemaRuleMode.Read,
            tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        _ = await client.RegisterSchemaAsync("versioned-payments-value", new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = WriterSchemaText,
            RuleSet = new SchemaRuleSet { EncodingRules = [writerRule] }
        });
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)]);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AutoRegisterSchemas = false, RuleExecutor = executor });
        var writerSchema = (Avro.RecordSchema)AvroSchema.Parse(WriterSchemaText);
        var record = new GenericRecord(writerSchema);
        record.Add("secret", "versioned-secret");
        var output = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = "versioned-payments",
            Component = SerializationComponent.Value
        };

        serializer.Serialize(record, ref output, context);
        _ = await client.RegisterSchemaAsync("versioned-payments-value", new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = ReaderSchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [readerRule] }
        });
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            client,
            new AvroDeserializerConfig { UseLatestVersion = true, RuleExecutor = executor });
        GenericRecord result = deserializer.Deserialize(output.WrittenMemory, context);

        await Assert.That((string)result["prefix"]!).IsEqualTo("");
        await Assert.That((string)result["secret"]!).IsEqualTo("versioned-secret");
    }

    [Test]
    public async Task AvroSerializer_TaggedFixedField_IsRejected()
    {
        const string SchemaText = """
            {
                "type": "record",
                "name": "FixedPayment",
                "namespace": "test",
                "fields": [
                    { "name": "seed", "type": { "type": "fixed", "name": "Account", "size": 16 } },
                    {
                        "name": "account",
                        "type": {
                            "type": "Account",
                            "logicalType": "decimal",
                            "precision": 20,
                            "scale": 2
                        },
                        "confluent:tags": ["PII"]
                    }
                ]
            }
            """;
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        _ = await client.RegisterSchemaAsync("fixed-payments-value", new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        });
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)]);
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            client,
            new AvroSerializerConfig { AutoRegisterSchemas = false, RuleExecutor = executor });
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(avroSchema);
        record.Add("seed", new GenericFixed((Avro.FixedSchema)avroSchema["seed"].Schema, new byte[16]));
        record.Add("account", new Avro.AvroDecimal(new System.Numerics.BigInteger(123_45), 2));
        var buffer = new ArrayBufferWriter<byte>();

        await Assert.That(Serialize).Throws<SchemaRegistryRuleException>();

        void Serialize()
        {
            serializer.Serialize(record, ref buffer, new SerializationContext
            {
                Topic = "fixed-payments",
                Component = SerializationComponent.Value
            });
        }
    }

    [Test]
    public async Task TransformSerializedPayload_CallerOwnedTaggedRule_ObservesTagMutations()
    {
        var ruleTags = new HashSet<string>(StringComparer.Ordinal) { "PII" };
        var metadataTags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["$.ssn"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
        };
        SchemaRule rule = CreateRule(tags: ruleTags);
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}",
            Metadata = new SchemaMetadata { Tags = metadataTags },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        byte[] payload = """{"name":"Ada","ssn":"123-45-6789"}"""u8.ToArray();

        _ = handler.TransformSerializedPayload(payload, context);
        metadataTags["$.ssn"] = new HashSet<string>(StringComparer.Ordinal) { "PUBLIC" };

        await Assert.That(() => handler.TransformSerializedPayload(payload, context))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("did not match");

        ruleTags.Clear();
        ruleTags.Add("PUBLIC");
        metadataTags.Remove("$.ssn");
        metadataTags["$.name"] = new HashSet<string>(StringComparer.Ordinal) { "PUBLIC" };

        byte[] encrypted = handler.TransformSerializedPayload(payload, context).ToArray();
        using var document = JsonDocument.Parse(encrypted);
        await Assert.That(document.RootElement.GetProperty("name").GetString()).IsNotEqualTo("Ada");
        await Assert.That(document.RootElement.GetProperty("ssn").GetString()).IsEqualTo("123-45-6789");
    }

    [Test]
    public async Task TransformSerializedPayload_CallerOwnedSortedTags_ObservesTagMutations()
    {
        var ruleTags = new SortedSet<string>(StringComparer.Ordinal) { "PII" };
        var fieldTags = new SortedSet<string>(StringComparer.Ordinal) { "PII" };
        SchemaRule rule = CreateRule(tags: ruleTags);
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}",
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["$.ssn"] = fieldTags
                }
            },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        byte[] payload = """{"ssn":"123-45-6789"}"""u8.ToArray();

        _ = handler.TransformSerializedPayload(payload, context);
        fieldTags.Clear();
        fieldTags.Add("PUBLIC");

        await Assert.That(() => handler.TransformSerializedPayload(payload, context))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("did not match");

        ruleTags.Clear();
        ruleTags.Add("PUBLIC");
        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);

        using var document = JsonDocument.Parse(encrypted);
        await Assert.That(document.RootElement.GetProperty("ssn").GetString()).IsNotEqualTo("123-45-6789");
    }

    [Test]
    public async Task TransformSerializedPayload_CallerOwnedSortedMetadata_ObservesSameCountReplacement()
    {
        var ruleTags = new HashSet<string>(StringComparer.Ordinal) { "PII" };
        var metadataTags = new SortedDictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["$.ssn"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
        };
        SchemaRule rule = CreateRule(tags: ruleTags);
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}",
            Metadata = new SchemaMetadata { Tags = metadataTags },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        byte[] payload = """{"name":"Ada","ssn":"123-45-6789"}"""u8.ToArray();

        _ = handler.TransformSerializedPayload(payload, context);
        metadataTags.Remove("$.ssn");
        metadataTags["$.name"] = new HashSet<string>(StringComparer.Ordinal) { "PII" };

        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);

        using var document = JsonDocument.Parse(encrypted);
        await Assert.That(document.RootElement.GetProperty("name").GetString()).IsNotEqualTo("Ada");
        await Assert.That(document.RootElement.GetProperty("ssn").GetString()).IsEqualTo("123-45-6789");
    }

    [Test]
    public async Task TransformSerializedPayload_UntrackableCallerOwnedTags_FailsClosed()
    {
        SchemaRule rule = CreateRule(tags: new UntrackableTagSet("PII"));
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, CreateTaggedSchema(rule));

        await Assert.That(() => handler.TransformSerializedPayload("""{"ssn":"secret"}"""u8.ToArray(), context))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("cannot be tracked for mutation");
    }

    [Test]
    public async Task TransformSerializedPayload_UntrackableMetadataMap_FailsClosed()
    {
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}",
            Metadata = new SchemaMetadata
            {
                Tags = new SortedList<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["$.ssn"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
                }
            },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);

        await Assert.That(() => handler.TransformSerializedPayload("""{"ssn":"secret"}"""u8.ToArray(), context))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("cannot be tracked for mutation");
    }

    [Test]
    public async Task TransformSerializedPayload_OversizedWorkspaceBuffers_AreNotRetained()
    {
        const int MaxRetainedBufferSize = 1024 * 1024;
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, CreateTaggedSchema(rule));
        string value = new string('x', MaxRetainedBufferSize + 1);
        byte[] payload = Encoding.UTF8.GetBytes($"{{\"ssn\":\"{value}\"}}");

        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
        (byte[]?[] outputs, byte[]?[] temporaries) = GetWorkspaceBuffers(handler);

        await Assert.That(outputs.Where(static buffer => buffer is not null).All(
            buffer => buffer!.Length <= MaxRetainedBufferSize)).IsTrue();
        await Assert.That(temporaries.Where(static buffer => buffer is not null).All(
            buffer => buffer!.Length <= MaxRetainedBufferSize)).IsTrue();
        GC.KeepAlive(encrypted);
    }

    [Test]
    public async Task TransformSerializedPayload_TaggedNestedArrayField_PreservesEscapedUtf8()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}",
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["$.items[1].secret"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
                }
            },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        byte[] payload = "{\"items\":[{\"secret\":\"plain\"},{\"secret\":\"line\\n\\\"雪\"}]}"u8.ToArray();

        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted, context);

        using var encryptedJson = JsonDocument.Parse(encrypted);
        using var decryptedJson = JsonDocument.Parse(decrypted);
        await Assert.That(encryptedJson.RootElement.GetProperty("items")[0].GetProperty("secret").GetString())
            .IsEqualTo("plain");
        await Assert.That(encryptedJson.RootElement.GetProperty("items")[1].GetProperty("secret").GetString())
            .IsNotEqualTo("line\n\"雪");
        await Assert.That(decryptedJson.RootElement.GetProperty("items")[1].GetProperty("secret").GetString())
            .IsEqualTo("line\n\"雪");
    }

    [Test]
    public async Task TransformSerializedPayload_TaggedObject_ThrowsRuleException()
    {
        SchemaRule rule = CreateRule(tags: new HashSet<string>(StringComparer.Ordinal) { "PII" });
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{}",
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["$"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
                }
            },
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        };
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);

        await Assert.That(() => handler.TransformSerializedPayload("{}"u8.ToArray(), context))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("StartObject");
    }

    [Test]
    public async Task TransformSerializedPayload_AesSiv_IsDeterministicAndDecrypts()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(
            CreateRule(parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = "payments-kek",
                ["encrypt.dek.algorithm"] = "AES256_SIV",
                ["encrypt.dek.expiry.days"] = "1"
            }));
        byte[] payload = "deterministic payload"u8.ToArray();

        ReadOnlyMemory<byte> encrypted1 = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> encrypted2 = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted1, context);

        await Assert.That(encrypted1.ToArray()).IsEquivalentTo(encrypted2.ToArray());
        await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task TransformSerializedPayload_DekExpiry_AddsConfluentVersionPrefix()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(
            CreateRule(parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = "payments-kek",
                ["encrypt.dek.expiry.days"] = "1"
            }));
        byte[] payload = "versioned payload"u8.ToArray();

        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted, context);

        await Assert.That(encrypted.Span[0]).IsEqualTo((byte)0);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(encrypted.Span[1..5])).IsEqualTo(1);
        await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task TransformSerializedPayload_CallerOwnedRule_ObservesParameterMutations()
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["encrypt.kek.name"] = "payments-kek",
            ["encrypt.dek.algorithm"] = "AES256_GCM"
        };
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule(parameters: parameters));

        _ = handler.TransformSerializedPayload("payload"u8.ToArray(), context);
        parameters["encrypt.dek.algorithm"] = "unsupported";

        await Assert.That(() => handler.TransformSerializedPayload("payload"u8.ToArray(), context))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("unsupported");
    }

    [Test]
    public async Task TransformSerializedPayload_CallerOwnedRule_ObservesWhitespaceParameterBecomingNonBlank()
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["encrypt.kek.name"] = "payments-kek",
            ["encrypt.dek.algorithm"] = " "
        };
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule(parameters: parameters));

        _ = handler.TransformSerializedPayload("payload"u8.ToArray(), context);
        parameters["encrypt.dek.algorithm"] = "unsupported";

        await Assert.That(() => handler.TransformSerializedPayload("payload"u8.ToArray(), context))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("unsupported");
    }

    [Test]
    public async Task TransformSerializedPayload_ConcurrentFirstUse_RegistersDekOnce()
    {
        FakeDekRegistryClient client = CreateDekClient();
        client.RegisterDekDelay = TimeSpan.FromMilliseconds(50);
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule());

        Task<ReadOnlyMemory<byte>>[] tasks = Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => handler.TransformSerializedPayload(Encoding.UTF8.GetBytes("payload-" + i), context)))
            .ToArray();

        await Task.WhenAll(tasks);

        await Assert.That(client.RegisterDekCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task TransformDeserializedPayload_ConcurrentFirstRead_GetsDekOnce()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule());
        byte[] payload = "payload"u8.ToArray();
        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
        client.ResetGetDekCallCount();
        client.GetDekDelay = TimeSpan.FromMilliseconds(50);

        Task<ReadOnlyMemory<byte>>[] tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => handler.TransformDeserializedPayload(encrypted, context)))
            .ToArray();

        await Task.WhenAll(tasks);

        foreach (Task<ReadOnlyMemory<byte>> task in tasks)
        {
            await Assert.That(task.Result.ToArray()).IsEquivalentTo(payload);
        }

        await Assert.That(client.GetDekCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task TransformPayload_RotatingSubjects_BoundsDekCachesAndClearsEvictedKeys()
    {
        const int SubjectCount = 257;
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        byte[] payload = "payload"u8.ToArray();
        byte[]? firstWriteKey = null;
        byte[]? firstReadKey = null;

        for (int i = 0; i < SubjectCount; i++)
        {
            string subject = $"orders-{i}-value";
            byte[] key = new byte[32];
            BinaryPrimitives.WriteInt32BigEndian(key, i + 1);
            client.AddDek(new Dek
            {
                KekName = "payments-kek",
                Subject = subject,
                Version = 1,
                Algorithm = DekAlgorithm.Aes256Gcm,
                KeyMaterial = Convert.ToBase64String(key)
            });

            SchemaRule rule = CreateRule();
            SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, subject: subject);
            byte[] encrypted = handler.TransformSerializedPayload(payload, context).ToArray();
            ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted, context);

            await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
            if (i == 0)
            {
                firstWriteKey = GetOnlyCachedDekKeyMaterial(handler, "_writeDeks");
                firstReadKey = GetOnlyCachedDekKeyMaterial(handler, "_readDeks");
            }
        }

        await Assert.That(GetCachedDekCount(handler, "_writeDeks")).IsEqualTo(256);
        await Assert.That(GetCachedDekCount(handler, "_readDeks")).IsEqualTo(256);
        await Assert.That(GetWorkspaceCipherCount(handler, "_gcmCiphers")).IsEqualTo(64);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        await Assert.That(firstWriteKey).IsNotNull();
        await Assert.That(firstReadKey).IsNotNull();
        await Assert.That(firstWriteKey!.All(static value => value == 0)).IsTrue();
        await Assert.That(firstReadKey!.All(static value => value == 0)).IsTrue();
    }

    [Test]
    public async Task TransformSerializedPayload_ConfluentKekAndDekNotFoundCodes_AutoRegisters()
    {
        var client = new FakeDekRegistryClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(
            CreateRule(parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = "payments-kek",
                ["encrypt.kms.type"] = LocalKmsProvider.DefaultType,
                ["encrypt.kms.key.id"] = "local://payments"
            }));
        byte[] payload = "payload"u8.ToArray();

        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted, context);

        await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
        await Assert.That(client.RegisterDekCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task TransformSerializedPayload_ConcurrentFirstDekRegistration_UsesRegisteredDek()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryCsfleRuleHandler writer = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule());
        client.BeforeRegisterDek = () => client.AddDek(new Dek
        {
            KekName = "payments-kek",
            Subject = "orders-value",
            Version = 1,
            Algorithm = DekAlgorithm.Aes256Gcm,
            KeyMaterial = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()),
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        byte[] payload = "raced payload"u8.ToArray();

        ReadOnlyMemory<byte> encrypted = writer.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = CreateHandler(client).TransformDeserializedPayload(encrypted, context);

        await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
        await Assert.That(client.RegisterDekCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task TransformSerializedPayload_ConcurrentDekRotation_UsesRegisteredVersion()
    {
        FakeDekRegistryClient client = CreateDekClient();
        client.AddDek(new Dek
        {
            KekName = "payments-kek",
            Subject = "orders-value",
            Version = 1,
            Algorithm = DekAlgorithm.Aes256Gcm,
            KeyMaterial = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray()),
            Timestamp = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds()
        });
        client.BeforeRegisterDek = () => client.AddDek(new Dek
        {
            KekName = "payments-kek",
            Subject = "orders-value",
            Version = 2,
            Algorithm = DekAlgorithm.Aes256Gcm,
            KeyMaterial = Convert.ToBase64String(Enumerable.Repeat((byte)2, 32).ToArray()),
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        SchemaRegistryCsfleRuleHandler writer = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(
            CreateRule(parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = "payments-kek",
                ["encrypt.dek.expiry.days"] = "1"
            }));
        byte[] payload = "rotated payload"u8.ToArray();

        ReadOnlyMemory<byte> encrypted = writer.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = CreateHandler(client).TransformDeserializedPayload(encrypted, context);

        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(encrypted.Span[1..5])).IsEqualTo(2);
        await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
        await Assert.That(client.RegisterDekCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task TransformSerializedPayload_ConcurrentKekRegistration_UsesRegisteredKek()
    {
        var client = new FakeDekRegistryClient();
        client.BeforeRegisterKek = () => client.AddKek(new Kek
        {
            Name = "payments-kek",
            KmsType = LocalKmsProvider.DefaultType,
            KmsKeyId = "local://payments"
        });
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(
            CreateRule(parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = "payments-kek",
                ["encrypt.kms.type"] = LocalKmsProvider.DefaultType,
                ["encrypt.kms.key.id"] = "local://payments"
            }));
        byte[] payload = "payload"u8.ToArray();

        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
        ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted, context);

        await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
        await Assert.That(client.RegisterDekCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task SchemaRegistrySerializerDeserializer_AppliesCsfleRuleHooks()
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRule rule = CreateRule();
        Schema schema = CreateRuleSchema(rule);
        var executor = new SchemaRegistryRuleExecutor([CreateHandler(client)]);
        var serializer = new SchemaRegistrySerializer<string>(
            client,
            WriteUtf8,
            _ => schema,
            ruleExecutor: executor);
        var deserializer = SchemaRegistryDeserializer.Create<string>(
            client,
            static (payload, _) => Encoding.UTF8.GetString(payload.Span),
            ruleExecutor: executor);
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize("payload", ref buffer, context);
        string roundTripped = deserializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(roundTripped).IsEqualTo("payload");
        await Assert.That(buffer.WrittenMemory.Length).IsGreaterThan(5);
        await Assert.That(Encoding.UTF8.GetString(buffer.WrittenSpan[5..])).DoesNotContain("payload");
    }

    [Test]
    [Arguments(SchemaType.Avro)]
    [Arguments(SchemaType.Json)]
    [Arguments(SchemaType.Protobuf)]
    public async Task AliCloudKms_WholePayloadCsfle_IsSchemaFormatAgnostic(SchemaType schemaType)
    {
        var client = new FakeDekRegistryClient();
        client.AddKek(new Kek
        {
            Name = "alicloud-kek",
            KmsType = AliCloudKmsProvider.DefaultType,
            KmsKeyId = "alicloud-kms://cn-chengdu/alias%2Fcsfle"
        });
        SchemaRule rule = CreateRule(parameters: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["encrypt.kek.name"] = "alicloud-kek"
        });
        var schema = new Schema
        {
            SchemaType = schemaType,
            SchemaString = "{}",
            RuleSet = new SchemaRuleSet { EncodingRules = [rule] }
        };
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule, schema);
        // Rule handlers receive bytes after format serialization. This verifies AliCloud provider
        // dispatch remains independent of schema type; serializer hooks are covered above.
        byte[] payload = "format-independent-secret"u8.ToArray();
        var factory = new AliCloudTestClientFactory();
        var writer = new SchemaRegistryCsfleRuleHandler(
            client,
            [new AliCloudKmsProvider(factory)]);

        ReadOnlyMemory<byte> encrypted = writer.TransformSerializedPayload(payload, context);
        var reader = new SchemaRegistryCsfleRuleHandler(
            client,
            [new AliCloudKmsProvider(factory)]);
        ReadOnlyMemory<byte> decrypted = reader.TransformDeserializedPayload(encrypted, context);

        await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
        await Assert.That(encrypted.ToArray()).IsNotEquivalentTo(payload);
        await Assert.That(factory.EncryptCount).IsEqualTo(1);
        await Assert.That(factory.DecryptCount).IsEqualTo(1);
    }

    [Test]
    public async Task TransformSerializedPayload_MissingKekName_ThrowsRuleException()
    {
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(CreateDekClient());
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(
            CreateRule(parameters: new Dictionary<string, string>(StringComparer.Ordinal)));

        await Assert.That(() => handler.TransformSerializedPayload("payload"u8.ToArray(), context))
            .Throws<SchemaRegistryRuleException>()
            .WithMessageContaining("encrypt.kek.name");
    }

    [Test]
    public async Task TransformSerializedPayload_UnknownProvider_DoesNotLeakPlaintext()
    {
        var client = new FakeDekRegistryClient();
        client.AddKek(new Kek
        {
            Name = "payments-kek",
            KmsType = "missing-kms",
            KmsKeyId = "local://payments"
        });
        var executor = new SchemaRegistryRuleExecutor(
        [
            new SchemaRegistryCsfleRuleHandler(client, [])
        ]);
        Schema schema = CreateRuleSchema(CreateRule());

        SchemaRegistryRuleException? exception = await Assert.ThrowsAsync<SchemaRegistryRuleException>(
            () => Task.Run(() => executor.TransformSerializedPayload(
                "super-secret-payload"u8.ToArray(),
                CreateRuleContext(schema))));

        await Assert.That(exception!.Message).Contains("failed");
        await Assert.That(exception.Message).DoesNotContain("super-secret-payload");
    }

    [Test]
    public async Task TransformDeserializedPayload_InvalidDekMaterial_ThrowsRuleException()
    {
        FakeDekRegistryClient goodClient = CreateDekClient();
        SchemaRegistryCsfleRuleHandler handler = CreateHandler(goodClient);
        SchemaRule rule = CreateRule();
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule);
        ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload("payload"u8.ToArray(), context);

        FakeDekRegistryClient badClient = CreateDekClient();
        badClient.AddDek(new Dek
        {
            KekName = "payments-kek",
            Subject = "orders-value",
            Version = 1,
            Algorithm = DekAlgorithm.Aes256Gcm,
            KeyMaterial = Convert.ToBase64String([1, 2, 3])
        });
        SchemaRegistryCsfleRuleHandler badHandler = CreateHandler(badClient);

        SchemaRegistryRuleException? exception = await Assert.ThrowsAsync<SchemaRegistryRuleException>(
            () => Task.Run(() => badHandler.TransformDeserializedPayload(encrypted, context)));

        await Assert.That(exception!.Message).Contains("invalid DEK material length");
        await Assert.That(exception.Message).DoesNotContain(Convert.ToBase64String([1, 2, 3]));
    }

    [Test]
    public async Task TransformSerializedPayload_UnsupportedMode_IsSkippedByExecutor()
    {
        var client = new FakeDekRegistryClient();
        var executor = new SchemaRegistryRuleExecutor(
        [
            new SchemaRegistryCsfleRuleHandler(client, [])
        ]);
        Schema schema = CreateRuleSchema(CreateRule(mode: SchemaRuleMode.Upgrade));
        byte[] payload = "payload"u8.ToArray();

        ReadOnlyMemory<byte> result = executor.TransformSerializedPayload(payload, CreateRuleContext(schema));

        await Assert.That(result.ToArray()).IsEquivalentTo(payload);
        await Assert.That(client.GetKekCallCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(0L)]
    [Arguments(-1L)]
    [Arguments(-5 * TimeSpan.TicksPerSecond)]
    [Arguments((uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond + 1)]
    [Arguments(long.MaxValue)]
    public async Task Constructor_InvalidOperationTimeout_Throws(long ticks)
    {
        FakeDekRegistryClient client = CreateDekClient();
        var timeout = TimeSpan.FromTicks(ticks);
        LocalKmsProvider provider = CreateKmsProvider();
        Func<SchemaRegistryCsfleRuleHandler>[] constructors =
        [
            () => new SchemaRegistryCsfleRuleHandler(client, [provider], timeout),
            () => new SchemaRegistryCsfleRuleHandler(client, new SchemaRegistryKmsProviderRegistry([provider]), timeout)
        ];

        foreach (Func<SchemaRegistryCsfleRuleHandler> constructor in constructors)
        {
            ArgumentOutOfRangeException? exception = await Assert.That(constructor).Throws<ArgumentOutOfRangeException>();
            await Assert.That(exception!.ParamName).IsEqualTo("operationTimeout");
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments(Timeout.Infinite * TimeSpan.TicksPerMillisecond)]
    [Arguments((uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond)]
    public async Task Constructor_ValidOperationTimeout_EncryptsAndDecrypts(long? ticks)
    {
        TimeSpan? timeout = ticks is { } value ? TimeSpan.FromTicks(value) : null;
        LocalKmsProvider provider = CreateKmsProvider();
        SchemaRegistryCsfleRuleHandler[] handlers =
        [
            new(CreateDekClient(), [provider], timeout),
            new(CreateDekClient(), new SchemaRegistryKmsProviderRegistry([provider]), timeout)
        ];
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule());
        byte[] payload = "plain payload"u8.ToArray();

        foreach (SchemaRegistryCsfleRuleHandler handler in handlers)
        {
            ReadOnlyMemory<byte> encrypted = handler.TransformSerializedPayload(payload, context);
            ReadOnlyMemory<byte> decrypted = handler.TransformDeserializedPayload(encrypted, context);

            await Assert.That(decrypted.ToArray()).IsEquivalentTo(payload);
        }
    }

    private static SchemaRegistryCsfleRuleHandler CreateHandler(FakeDekRegistryClient client)
    {
        return new(client, [CreateKmsProvider()]);
    }

    private static LocalKmsProvider CreateKmsProvider()
    {
        return new(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["local://payments"] = s_kekMaterial
        });
    }

    private sealed class AliCloudTestClientFactory : IAliCloudKmsClientFactory, IAliCloudKmsClient
    {
        private int _encryptCount;
        private int _decryptCount;

        internal int EncryptCount => Volatile.Read(ref _encryptCount);
        internal int DecryptCount => Volatile.Read(ref _decryptCount);

        public IAliCloudKmsClient CreateClient(AliCloudKmsClientConfiguration configuration)
        {
            return this;
        }

        public ValueTask<byte[]> EncryptAsync(
            string keyId,
            ReadOnlyMemory<byte> plaintext,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _encryptCount);
            return ValueTask.FromResult(Transform(plaintext.Span));
        }

        public ValueTask<byte[]> DecryptAsync(
            ReadOnlyMemory<byte> ciphertext,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _decryptCount);
            return ValueTask.FromResult(Transform(ciphertext.Span));
        }

        private static byte[] Transform(ReadOnlySpan<byte> input)
        {
            byte[] output = input.ToArray();
            for (int index = 0; index < output.Length; index++)
            {
                output[index] ^= 0x5a;
            }

            return output;
        }
    }

    private sealed class TestAvroTaggedRuleHandler(
        string type,
        AvroTaggedFieldTransformer transformer,
        byte[]? replacement) : ISchemaRegistryRuleHandler
    {
        public string Type => type;

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            return transformer.Transform(
                payload,
                context,
                replacement,
                static (_, _, value) => value ?? throw new SchemaRegistryRuleException("Expected failure."));
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            return TransformSerializedPayload(payload, context);
        }
    }

    private sealed class ReentrantSerializeAction(string outerTopic) : ISchemaRegistryRuleAction
    {
        internal const string ActionType = "REENTER";

        internal Action Callback
        {
            get; set;
        } = null!;

        public string Type => ActionType;

        public void Run(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context,
            SchemaRegistryRuleException? exception)
        {
            if (context.Direction == SchemaRegistryRuleDirection.Write &&
                string.Equals(context.PayloadContext.Topic, outerTopic, StringComparison.Ordinal))
            {
                Callback();
            }
        }
    }

    private sealed class CapturingTaggedFieldTransformer : ISchemaRegistryTaggedFieldTransformer
    {
        internal byte[]? CapturedOutput
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> Transform<TState>(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context,
            TState state,
            SchemaRegistryFieldTransform<TState> transform)
        {
            ReadOnlyMemory<byte> transformed = transform(payload, context, state);
            if (!System.Runtime.InteropServices.MemoryMarshal.TryGetArray(transformed, out ArraySegment<byte> segment))
            {
                throw new InvalidOperationException("Expected an array-backed CSFLE field output.");
            }

            CapturedOutput = segment.Array;
            return transformed.ToArray();
        }
    }

    private static FakeDekRegistryClient CreateDekClient()
    {
        var client = new FakeDekRegistryClient();
        client.AddKek(new Kek
        {
            Name = "payments-kek",
            KmsType = LocalKmsProvider.DefaultType,
            KmsKeyId = "local://payments"
        });
        return client;
    }

    private static SchemaRegistryRuleHandlerContext CreateHandlerContext(
        SchemaRule rule,
        Schema? schema = null,
        string subject = "orders-value")
    {
        return new()
        {
            PayloadContext = CreateRuleContext(schema ?? CreateRuleSchema(rule), subject),
            Rule = rule,
            Direction = SchemaRegistryRuleDirection.Write
        };
    }

    private static SchemaRegistryRuleContext CreateRuleContext(
        Schema? schema,
        string subject = "orders-value")
    {
        return new()
        {
            Topic = "orders",
            Component = SerializationComponent.Value,
            SchemaId = 12,
            Subject = subject,
            Schema = schema,
            PayloadFormat = schema?.SchemaType == SchemaType.Json
                ? SchemaRegistryPayloadFormat.Json
                : SchemaRegistryPayloadFormat.Custom
        };
    }

    private static Schema CreateTaggedSchema(SchemaRule rule)
    {
        return new()
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{"type":"object"}""",
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
                {
                    ["$.ssn"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
                }
            },
            RuleSet = new SchemaRuleSet
            {
                EncodingRules = [rule]
            }
        };
    }

    private static Schema CreateRuleSchema(SchemaRule rule)
    {
        return new()
        {
            SchemaType = SchemaType.Avro,
            SchemaString = "{}",
            RuleSet = new SchemaRuleSet
            {
                EncodingRules = [rule]
            }
        };
    }

    private static SchemaRule CreateRule(
        SchemaRuleMode mode = SchemaRuleMode.WriteRead,
        IReadOnlySet<string>? tags = null,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        return new()
        {
            Name = "encryptPii",
            Kind = SchemaRuleKind.Transform,
            Mode = mode,
            Type = SchemaRegistryCsfleRuleHandler.EncryptRuleType,
            Tags = tags,
            Parameters = parameters ?? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = "payments-kek"
            }
        };
    }

    private static byte[] WriteAvroRecord(Avro.RecordSchema schema, byte[] value)
    {
        var record = new GenericRecord(schema);
        record.Add("secret", value);
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        new GenericDatumWriter<GenericRecord>(schema).Write(record, encoder);
        encoder.Flush();
        return stream.ToArray();
    }

    private static byte[] WriteCollectionPayload(byte[] secret, long count)
    {
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        encoder.WriteBytes(secret);
        encoder.WriteLong(count);
        encoder.WriteLong(0);
        encoder.Flush();
        return stream.ToArray();
    }

    private static byte[] WriteBytesCollectionPayload(
        bool map,
        bool negativeCount,
        byte[] first,
        byte[] second)
    {
        using var blockStream = new MemoryStream();
        var blockEncoder = new BinaryEncoder(blockStream);
        if (map)
        {
            blockEncoder.WriteString("first");
        }

        blockEncoder.WriteBytes(first);
        if (map)
        {
            blockEncoder.WriteString("second");
        }

        blockEncoder.WriteBytes(second);
        blockEncoder.Flush();
        byte[] block = blockStream.ToArray();

        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        encoder.WriteLong(negativeCount ? -2 : 2);
        if (negativeCount)
        {
            encoder.WriteLong(block.Length);
        }

        encoder.Flush();
        stream.Write(block);
        encoder.WriteLong(0);
        encoder.Flush();
        return stream.ToArray();
    }

    private static byte[] WriteInvalidNegativeCollectionBlock(bool truncatedSize)
    {
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        encoder.WriteLong(-1);
        if (!truncatedSize)
        {
            encoder.WriteLong(10);
        }

        encoder.Flush();
        return stream.ToArray();
    }

    private static byte[] WriteZeroWidthArrayThenSecret(long count, byte[] secret)
    {
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        encoder.WriteLong(count);
        encoder.WriteLong(0);
        encoder.WriteBytes(secret);
        encoder.Flush();
        return stream.ToArray();
    }

    private static byte[] WriteAvroStringRecord(Avro.RecordSchema schema, string value)
    {
        var record = new GenericRecord(schema);
        record.Add("secret", value);
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        new GenericDatumWriter<GenericRecord>(schema).Write(record, encoder);
        encoder.Flush();
        return stream.ToArray();
    }

    private static byte[] ReadAvroBytes(Avro.RecordSchema schema, ReadOnlyMemory<byte> payload)
    {
        using var stream = new MemoryStream(payload.ToArray());
        GenericRecord record = new GenericDatumReader<GenericRecord>(schema, schema)
            .Read(new GenericRecord(schema), new BinaryDecoder(stream));
        return (byte[])record["secret"]!;
    }

    private static void WriteUtf8(string value, IBufferWriter<byte> writer)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        bytes.CopyTo(writer.GetSpan(bytes.Length));
        writer.Advance(bytes.Length);
    }

    private static (byte[]?[] Outputs, byte[]?[] Temporaries) GetWorkspaceBuffers(
        SchemaRegistryCsfleRuleHandler handler)
    {
        object workspace = GetWorkspace(handler);
        Type workspaceType = workspace.GetType();
        return (
            (byte[]?[])workspaceType.GetField("_outputs", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(workspace)!,
            (byte[]?[])workspaceType.GetField("_temporaries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(workspace)!);
    }

    private static byte[]?[] GetAvroWorkspaceOutputs()
    {
        object workspace = typeof(AvroTaggedFieldTransformer)
            .GetField("s_threadWorkspace", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        return (byte[]?[])workspace.GetType()
            .GetField("_outputs", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(workspace)!;
    }

    private static object GetWorkspace(SchemaRegistryCsfleRuleHandler handler)
    {
        object workspaces = typeof(SchemaRegistryCsfleRuleHandler)
            .GetField("s_threadWorkspaces", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        object?[] arguments = new object?[] { handler, null };
        bool found = (bool)workspaces.GetType().GetMethod("TryGetValue")!.Invoke(workspaces, arguments)!;
        if (!found)
        {
            throw new InvalidOperationException("CSFLE workspace was not created.");
        }

        return arguments[1]!;
    }

    private static int GetCachedDekCount(SchemaRegistryCsfleRuleHandler handler, string fieldName)
    {
        object cache = typeof(SchemaRegistryCsfleRuleHandler)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(handler)!;
        return (int)cache.GetType().GetProperty("Count")!.GetValue(cache)!;
    }

    private static int GetWorkspaceCipherCount(
        SchemaRegistryCsfleRuleHandler handler,
        string fieldName)
    {
        object workspace = GetWorkspace(handler);
        object cache = workspace.GetType()
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(workspace)!;
        return (int)cache.GetType().GetProperty("Count")!.GetValue(cache)!;
    }

    private static byte[] GetOnlyCachedDekKeyMaterial(
        SchemaRegistryCsfleRuleHandler handler,
        string fieldName)
    {
        object cache = typeof(SchemaRegistryCsfleRuleHandler)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(handler)!;
        var values = (System.Collections.IEnumerable)cache.GetType().GetProperty("Values")!.GetValue(cache)!;
        object entry = values.Cast<object>().Single();
        object lazy = entry.GetType().GetField("_value", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(entry)!;
        object resolved = lazy.GetType().GetProperty("Value")!.GetValue(lazy)!;
        return (byte[])resolved.GetType().GetProperty("KeyMaterial")!.GetValue(resolved)!;
    }

    private sealed class UntrackableTagSet(params string[] tags) : IReadOnlySet<string>
    {
        private readonly HashSet<string> _tags = new(tags, StringComparer.Ordinal);

        public int Count => _tags.Count;

        public bool Contains(string item)
        {
            return _tags.Contains(item);
        }

        public IEnumerator<string> GetEnumerator()
        {
            return _tags.GetEnumerator();
        }

        public bool IsProperSubsetOf(IEnumerable<string> other)
        {
            return _tags.IsProperSubsetOf(other);
        }

        public bool IsProperSupersetOf(IEnumerable<string> other)
        {
            return _tags.IsProperSupersetOf(other);
        }

        public bool IsSubsetOf(IEnumerable<string> other)
        {
            return _tags.IsSubsetOf(other);
        }

        public bool IsSupersetOf(IEnumerable<string> other)
        {
            return _tags.IsSupersetOf(other);
        }

        public bool Overlaps(IEnumerable<string> other)
        {
            return _tags.Overlaps(other);
        }

        public bool SetEquals(IEnumerable<string> other)
        {
            return _tags.SetEquals(other);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    private sealed class FakeDekRegistryClient : ISchemaRegistryClient
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, Schema> _schemasById = new();
        private readonly Dictionary<string, List<(int Version, int Id, Schema Schema)>> _schemasBySubject = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Kek> _keks = new(StringComparer.Ordinal);
        private readonly Dictionary<(string KekName, string Subject, int Version, DekAlgorithm Algorithm), Dek> _deksByVersion = new();
        private readonly Dictionary<(string KekName, string Subject, DekAlgorithm Algorithm), Dek> _latestDeks = new();
        private int _nextSchemaId = 1;
        private int _getKekCallCount;
        private int _getDekCallCount;
        private int _registerDekCallCount;

        public TimeSpan GetDekDelay
        {
            get; set;
        }

        public TimeSpan RegisterDekDelay
        {
            get; set;
        }

        public string? RegisteredDekKeyMaterial
        {
            get; set;
        }

        public RegisterDekRequest? LastRegisterDekRequest
        {
            get; private set;
        }

        public Action? BeforeRegisterDek
        {
            get; set;
        }

        public Action? BeforeRegisterKek
        {
            get; set;
        }

        public int GetKekCallCount
        {
            get
            {
                lock (_gate)
                {
                    return _getKekCallCount;
                }
            }
        }

        public int RegisterDekCallCount
        {
            get
            {
                lock (_gate)
                {
                    return _registerDekCallCount;
                }
            }
        }

        public int GetDekCallCount
        {
            get
            {
                lock (_gate)
                {
                    return _getDekCallCount;
                }
            }
        }

        public void ResetGetDekCallCount()
        {
            lock (_gate)
            {
                _getDekCallCount = 0;
            }
        }

        public void AddKek(Kek kek)
        {
            lock (_gate)
            {
                _keks[kek.Name] = kek;
            }
        }

        public void AddDek(Dek dek)
        {
            lock (_gate)
            {
                AddDekCore(dek);
            }
        }

        private void AddDekCore(Dek dek)
        {
            _deksByVersion[(dek.KekName, dek.Subject, dek.Version, dek.Algorithm)] = dek;
            (string KekName, string Subject, DekAlgorithm Algorithm) key = (dek.KekName, dek.Subject, dek.Algorithm);
            if (!_latestDeks.TryGetValue(key, out Dek? latest) || dek.Version >= latest.Version)
            {
                _latestDeks[key] = dek;
            }
        }

        public Task<Kek> GetKekAsync(
            string name,
            bool deleted = false,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _getKekCallCount++;
                if (_keks.TryGetValue(name, out Kek? kek) && (deleted || !kek.Deleted))
                {
                    return Task.FromResult(kek);
                }
            }

            throw new SchemaRegistryException(40470, $"KEK '{name}' not found");
        }

        public Task<Kek> RegisterKekAsync(
            RegisterKekRequest request,
            bool testSharing = false,
            CancellationToken cancellationToken = default)
        {
            BeforeRegisterKek?.Invoke();
            lock (_gate)
            {
                if (_keks.ContainsKey(request.Name))
                {
                    throw new SchemaRegistryException(40971, $"KEK '{request.Name}' already exists");
                }

                var kek = new Kek
                {
                    Name = request.Name,
                    KmsType = request.KmsType,
                    KmsKeyId = request.KmsKeyId,
                    KmsProps = request.KmsProps
                };
                _keks[kek.Name] = kek;
                return Task.FromResult(kek);
            }
        }

        public Task<Dek> GetDekAsync(
            string kekName,
            string subject,
            DekAlgorithm? algorithm = null,
            bool deleted = false,
            CancellationToken cancellationToken = default)
        {
            return GetDekAsync(kekName, subject, 1, algorithm ?? DekAlgorithm.Aes256Gcm, deleted, cancellationToken);
        }

        public Task<Dek> GetDekAsync(
            string kekName,
            string subject,
            int version,
            bool deleted = false,
            CancellationToken cancellationToken = default)
        {
            return GetDekAsync(kekName, subject, version, DekAlgorithm.Aes256Gcm, deleted, cancellationToken);
        }

        public Task<Dek> GetDekAsync(
            string kekName,
            string subject,
            int version,
            DekAlgorithm algorithm,
            bool deleted = false,
            CancellationToken cancellationToken = default)
        {
            if (GetDekDelay > TimeSpan.Zero)
            {
                Thread.Sleep(GetDekDelay);
            }

            lock (_gate)
            {
                _getDekCallCount++;
                bool found = version == -1
                    ? _latestDeks.TryGetValue((kekName, subject, algorithm), out Dek? dek)
                    : _deksByVersion.TryGetValue((kekName, subject, version, algorithm), out dek);
                if (found && (deleted || !dek!.Deleted))
                {
                    return Task.FromResult(dek!);
                }
            }

            throw new SchemaRegistryException(40471, $"DEK version '{version}' not found for algorithm '{algorithm}'");
        }

        public Task<Dek> RegisterDekAsync(
            string kekName,
            RegisterDekRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRegisterDekRequest = request;
            BeforeRegisterDek?.Invoke();
            if (RegisterDekDelay > TimeSpan.Zero)
            {
                Thread.Sleep(RegisterDekDelay);
            }

            lock (_gate)
            {
                _registerDekCallCount++;
                DekAlgorithm algorithm = request.Algorithm ?? DekAlgorithm.Aes256Gcm;
                if (_deksByVersion.ContainsKey((kekName, request.Subject, request.Version ?? 1, algorithm)))
                {
                    throw new SchemaRegistryException(40972, $"DEK for subject '{request.Subject}' already exists");
                }

                var dek = new Dek
                {
                    KekName = kekName,
                    Subject = request.Subject,
                    Version = request.Version ?? 1,
                    Algorithm = algorithm,
                    EncryptedKeyMaterial = request.EncryptedKeyMaterial,
                    KeyMaterial = RegisteredDekKeyMaterial,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                AddDekCore(dek);
                return Task.FromResult(dek);
            }
        }

        public Task<int> RegisterSchemaAsync(string subject, Schema schema, CancellationToken cancellationToken = default)
        {
            int id = _nextSchemaId++;
            _schemasById[id] = schema;
            if (!_schemasBySubject.TryGetValue(subject, out List<(int Version, int Id, Schema Schema)>? versions))
            {
                versions = [];
                _schemasBySubject[subject] = versions;
            }

            versions.Add((versions.Count + 1, id, schema));
            return Task.FromResult(id);
        }

        public Task<Schema> GetSchemaAsync(int id, CancellationToken cancellationToken = default)
        {
            if (_schemasById.TryGetValue(id, out Schema? schema))
            {
                return Task.FromResult(schema);
            }

            throw new SchemaRegistryException(40403, $"Schema '{id}' not found");
        }

        public Task<Schema> GetSchemaAsync(
            int id,
            string subject,
            CancellationToken cancellationToken = default)
        {
            if (_schemasBySubject.TryGetValue(subject, out List<(int Version, int Id, Schema Schema)>? schemas))
            {
                for (int i = 0; i < schemas.Count; i++)
                {
                    if (schemas[i].Id == id)
                    {
                        return Task.FromResult(schemas[i].Schema);
                    }
                }
            }

            throw new SchemaRegistryException(40403, $"Schema '{id}' not found under subject '{subject}'");
        }

        public Task<RegisteredSchema> GetSchemaBySubjectAsync(
            string subject,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            if (!_schemasBySubject.TryGetValue(subject, out List<(int Version, int Id, Schema Schema)>? versions) || versions.Count == 0)
            {
                throw new SchemaRegistryException(40401, $"Subject '{subject}' not found");
            }

            (int Version, int Id, Schema Schema) entry = version == "latest"
                ? versions[^1]
                : versions.First(item => item.Version == int.Parse(version, System.Globalization.CultureInfo.InvariantCulture));
            return Task.FromResult(new RegisteredSchema
            {
                Id = entry.Id,
                Subject = subject,
                Version = entry.Version,
                Schema = entry.Schema
            });
        }

        public Task<RegisteredSchema> LookupSchemaAsync(
            string subject,
            Schema schema,
            bool ignoreDeletedSchemas = true,
            bool normalize = false,
            CancellationToken cancellationToken = default)
        {
            if (_schemasBySubject.TryGetValue(subject, out List<(int Version, int Id, Schema Schema)>? versions))
            {
                for (int i = 0; i < versions.Count; i++)
                {
                    (int Version, int Id, Schema Schema) entry = versions[i];
                    if (!ReferenceEquals(entry.Schema, schema)
                        && !SchemasAreEquivalent(entry.Schema, schema))
                    {
                        continue;
                    }

                    return Task.FromResult(new RegisteredSchema
                    {
                        Id = entry.Id,
                        Subject = subject,
                        Version = entry.Version,
                        Schema = entry.Schema
                    });
                }
            }

            throw new SchemaRegistryException(40403, $"Schema was not found under subject '{subject}'");
        }

        private static bool SchemasAreEquivalent(Schema left, Schema right)
        {
            if (left.SchemaType != right.SchemaType)
            {
                return false;
            }

            if (string.Equals(left.SchemaString, right.SchemaString, StringComparison.Ordinal))
            {
                return true;
            }

            if (left.SchemaType == SchemaType.Avro)
            {
                return AvroSchema.Parse(left.SchemaString)
                    .Equals(AvroSchema.Parse(right.SchemaString));
            }

            try
            {
                using var leftDocument = JsonDocument.Parse(left.SchemaString);
                using var rightDocument = JsonDocument.Parse(right.SchemaString);
                return JsonElement.DeepEquals(leftDocument.RootElement, rightDocument.RootElement);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        public Task<int> GetOrRegisterSchemaAsync(string subject, Schema schema, CancellationToken cancellationToken = default)
        {
            if (_schemasBySubject.TryGetValue(subject, out List<(int Version, int Id, Schema Schema)>? versions))
            {
                (int Version, int Id, Schema Schema) existing = versions.FirstOrDefault(item => item.Schema.SchemaString == schema.SchemaString);
                if (existing != default)
                {
                    return Task.FromResult(existing.Id);
                }
            }

            return RegisterSchemaAsync(subject, schema, cancellationToken);
        }

        public Task<IReadOnlyList<string>> GetAllSubjectsAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<string>>(_schemasBySubject.Keys.ToList());
        }

        public Task<IReadOnlyList<int>> GetVersionsAsync(string subject, CancellationToken cancellationToken = default)
        {
            if (!_schemasBySubject.TryGetValue(subject, out List<(int Version, int Id, Schema Schema)>? versions))
            {
                throw new SchemaRegistryException(40401, $"Subject '{subject}' not found");
            }

            return Task.FromResult<IReadOnlyList<int>>(versions.Select(static item => item.Version).ToList());
        }

        public Task<bool> IsCompatibleAsync(
            string subject,
            Schema schema,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<int>> DeleteSubjectAsync(
            string subject,
            bool permanent = false,
            CancellationToken cancellationToken = default)
        {
            if (!_schemasBySubject.Remove(subject, out List<(int Version, int Id, Schema Schema)>? versions))
            {
                throw new SchemaRegistryException(40401, $"Subject '{subject}' not found");
            }

            foreach ((int _, int id, Schema _) in versions)
            {
                _schemasById.Remove(id);
            }

            return Task.FromResult<IReadOnlyList<int>>(versions.Select(static item => item.Version).ToList());
        }

        public void Dispose()
        {
        }
    }
}
