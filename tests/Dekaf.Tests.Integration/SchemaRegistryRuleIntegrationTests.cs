using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Serialization;
using Avro.Generic;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Json;
using Dekaf.SchemaRegistry.Jsonata;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using Dekaf.Tests.Integration.Protos;
using Google.Protobuf;
using AvroSchema = Avro.Schema;

namespace Dekaf.Tests.Integration;

[Category("Serialization")]
[Timeout(120_000)]
[ClassDataSource<KafkaWithSchemaRegistryContainer>(Shared = SharedType.PerTestSession)]
public sealed class SchemaRegistryRuleIntegrationTests(KafkaWithSchemaRegistryContainer testInfra)
{
    [Test]
    [Arguments("AES256_GCM", null, false, false)]
    [Arguments("AES256_SIV", null, false, false)]
    [Arguments("AES256_GCM", null, false, true)]
    [Arguments("AES256_SIV", null, false, true)]
    [Arguments("AES256_GCM", "KEK", false, false)]
    [Arguments("AES256_GCM", "DEK", false, false)]
    [Arguments("AES256_SIV", "KEK", true, false)]
    [Arguments("AES256_SIV", "DEK", true, false)]
    public async Task RegisteredAvroCsfleRule_ProduceConsume_RoundTripsTaggedField(
        string algorithm, string? deletedKey, bool versioned, bool shared, CancellationToken cancellationToken)
    {
        const string SchemaText = """
            {
              "type": "record",
              "name": "EncryptedPayment",
              "namespace": "Dekaf.Tests.Integration",
              "fields": [
                { "name": "id", "type": "string" },
                { "name": "secret", "type": "string", "confluent:tags": ["PII"] }
              ]
            }
            """;
        string topic = await testInfra.CreateTestTopicAsync();
        using var registryClient = new CsfleTestRegistryClient(
            new SchemaRegistryClient(new SchemaRegistryConfig
            {
                Url = testInfra.RegistryUrl
            }));
        var rule = new SchemaRule
        {
            Name = "encrypt-pii",
            Kind = SchemaRuleKind.Transform,
            Mode = SchemaRuleMode.WriteRead,
            Type = SchemaRegistryCsfleRuleHandler.EncryptRuleType,
            Tags = new HashSet<string>(StringComparer.Ordinal) { "PII" },
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["encrypt.kek.name"] = $"integration-kek-{Guid.NewGuid():N}",
                ["encrypt.dek.algorithm"] = algorithm,
                ["encrypt.dek.expiry.days"] = versioned ? "1" : "0",
                ["encrypt.kms.type"] = LocalKmsProvider.DefaultType,
                ["encrypt.kms.key.id"] = "local://integration"
            }
        };
        if (shared)
        {
            await registryClient.RegisterKekAsync(new RegisterKekRequest
            {
                Name = rule.Parameters!["encrypt.kek.name"],
                KmsType = LocalKmsProvider.DefaultType,
                KmsKeyId = "local://integration",
                Shared = true
            }, cancellationToken: cancellationToken);
        }

        await registryClient.RegisterSchemaAsync($"{topic}-value", new Schema
        {
            SchemaType = SchemaType.Avro,
            SchemaString = SchemaText,
            RuleSet = new SchemaRuleSet { DomainRules = [rule] }
        }, cancellationToken);
        var kms = new LocalKmsProvider(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["local://integration"] = Enumerable.Range(1, 32).Select(static value => (byte)value).ToArray()
        });
        var executor = new SchemaRegistryRuleExecutor(
        [
            new SchemaRegistryCsfleRuleHandler(registryClient, shared ? [] : [kms])
        ]);
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(SchemaText);
        var record = new GenericRecord(avroSchema);
        record.Add("id", "payment-1");
        record.Add("secret", "account-secret");
        await using var serializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registryClient,
            new AvroSerializerConfig { AutoRegisterSchemas = false, RuleExecutor = executor });
        SerializationContext serializationContext = CreateContext(topic);
        var encrypted = new ArrayBufferWriter<byte>();
        serializer.Serialize(record, ref encrypted, serializationContext);

        await Assert.That(encrypted.WrittenSpan.IndexOf("account-secret"u8)).IsEqualTo(-1);
        await Assert.That(encrypted.WrittenSpan.IndexOf("payment-1"u8)).IsGreaterThanOrEqualTo(0);

        await using IKafkaProducer<string, GenericRecord> producer = await Kafka.CreateProducer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(new ProducerMessage<string, GenericRecord>
        {
            Topic = topic,
            Key = "key",
            Value = record
        }, cancellationToken);
        registryClient.KekDeleted = deletedKey == "KEK";
        registryClient.DekDeleted = deletedKey == "DEK";
        int keyRegistrations = registryClient.KeyRegistrationCount;
        var readerExecutor = new SchemaRegistryRuleExecutor(
        [
            new SchemaRegistryCsfleRuleHandler(registryClient, shared ? [] : [kms])
        ]);
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
            registryClient,
            new AvroDeserializerConfig { RuleExecutor = readerExecutor });
        await using IKafkaConsumer<string, GenericRecord> consumer = await Kafka.CreateConsumer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"avro-csfle-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(deserializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        GenericRecord? consumed = null;
        await foreach (ConsumeResult<string, GenericRecord> message in consumer.ConsumeAsync(cts.Token))
        {
            consumed = message.Value;
            break;
        }

        await Assert.That((string)consumed!["id"]!).IsEqualTo("payment-1");
        await Assert.That((string)consumed["secret"]!).IsEqualTo("account-secret");
        await Assert.That(registryClient.KeyRegistrationCount).IsEqualTo(keyRegistrations);
    }

    [Test]
    public async Task RegisteredJsonataMigrationRule_UseLatestVersion_TransformsPayload(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        string subject = $"{topic}-value";
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        var v1 = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "object", "properties": { "first": { "type": "string" }, "last": { "type": "string" } }, "additionalProperties": false }"""
        };
        var v2 = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "object", "properties": { "first": { "type": "string" }, "last": { "type": "string" }, "fullName": { "type": "string" } }, "additionalProperties": false }""",
            RuleSet = new SchemaRuleSet
            {
                MigrationRules =
                [
                    new SchemaRule
                    {
                        Name = "add-full-name",
                        Kind = SchemaRuleKind.Transform,
                        Mode = SchemaRuleMode.Upgrade,
                        Type = JsonataSchemaRegistryRuleHandler.RuleType,
                        Expr = "$merge([$, {'fullName': first & ' ' & last}])"
                    }
                ]
            }
        };
        int writerId = await registryClient.RegisterSchemaAsync(subject, v1, cancellationToken);
        await registryClient.RegisterSchemaAsync(subject, v2, cancellationToken);
        var executor = new SchemaRegistryRuleExecutor([new JsonataSchemaRegistryRuleHandler()]);
        await using var deserializer = new JsonSchemaRegistryDeserializer<System.Text.Json.JsonElement>(
            registryClient,
            SchemaRegistryRuleJsonContext.Default.JsonElement,
            new SchemaRegistryDeserializerConfig { UseLatestVersion = true },
            ruleExecutor: executor);
        ReadOnlySpan<byte> payload = """{"first":"Ada","last":"Lovelace"}"""u8;
        byte[] wire = new byte[5 + payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(wire.AsSpan(1, 4), writerId);
        payload.CopyTo(wire.AsSpan(5));

        System.Text.Json.JsonElement result = deserializer.Deserialize(wire, CreateContext(topic));

        await Assert.That(result.GetProperty("fullName").GetString()).IsEqualTo("Ada Lovelace");
    }

    [Test]
    [Arguments("JSONATA")]
    [Arguments("CEL")]
    public async Task RegisteredAliasedRuleOutputs_UseLatestVersion_ValidatesReaderRepresentation(
        string ruleType, CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        string subject = $"{topic}-value";
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        await registryClient.UpdateCompatibilityAsync(SchemaCompatibilityLevel.None, subject, cancellationToken);

        SchemaRule CreateTransformRule(string property, int value)
        {
            return new()
            {
                Name = $"{property}-{value}",
                Kind = SchemaRuleKind.Transform,
                Mode = SchemaRuleMode.Read,
                Type = ruleType,
                Expr = ruleType == "JSONATA" ? $"{{'{property}': {value}}}" : $"'{{\"{property}\":{value}}}'"
            };
        }

        var writer = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{ \"required\": [\"old\"], \"properties\": { \"old\": { \"type\": \"integer\" } }, \"additionalProperties\": false }",
            RuleSet = new SchemaRuleSet { EncodingRules = [CreateTransformRule("old", 1)] }
        };
        var reader = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{ \"required\": [\"new\"], \"properties\": { \"new\": { \"type\": \"integer\" } }, \"additionalProperties\": false }",
            RuleSet = new SchemaRuleSet { DomainRules = [CreateTransformRule("new", 1)] }
        };
        int writerId = await registryClient.RegisterSchemaAsync(subject, writer, cancellationToken);
        await registryClient.RegisterSchemaAsync(subject, reader, cancellationToken);
        ISchemaRegistryRuleHandler handler = ruleType == "JSONATA"
            ? (ISchemaRegistryRuleHandler)new JsonataSchemaRegistryRuleHandler()
            : new CelSchemaRegistryRuleHandler();
        await using var deserializer = new JsonSchemaRegistryDeserializer<System.Text.Json.JsonElement>(
            registryClient,
            SchemaRegistryRuleJsonContext.Default.JsonElement,
            new JsonSchemaValidationOptions
            {
                ValidatorFactory = new StreamingJsonSchemaValidatorFactory(registryClient),
                Mode = JsonSchemaValidationMode.Deserialize
            },
            new SchemaRegistryDeserializerConfig { UseLatestVersion = true },
            ruleExecutor: new SchemaRegistryRuleExecutor([handler]));
        byte[] wire = new byte[7];
        BinaryPrimitives.WriteInt32BigEndian(wire.AsSpan(1, 4), writerId);
        "{}"u8.CopyTo(wire.AsSpan(5));

        System.Text.Json.JsonElement result = await Task.Factory.StartNew(() =>
        {
            // Fresh thread makes CEL's replacement cursor deterministic. Decode hits
            // the first cached value; the domain transform then overwrites that slot.
            if (ruleType == "CEL")
            {
                for (int value = 1; value <= 8; value++)
                {
                    _ = handler.TransformDeserializedPayload(ReadOnlyMemory<byte>.Empty,
                        new SchemaRegistryRuleHandlerContext
                        {
                            PayloadContext = new SchemaRegistryRuleContext
                            {
                                Topic = topic,
                                Component = SerializationComponent.Value,
                                SchemaId = writerId,
                                Schema = writer,
                                PayloadFormat = SchemaRegistryPayloadFormat.Json
                            },
                            Rule = CreateTransformRule("old", value),
                            Direction = SchemaRegistryRuleDirection.Read
                        });
                }
            }

            return deserializer.Deserialize(wire, CreateContext(topic));
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Assert.That(result.GetProperty("new").GetInt32()).IsEqualTo(1);
        await Assert.That(result.TryGetProperty("old", out _)).IsFalse();
    }

    [Test]
    public async Task RegisteredJsonataIdentityRule_UseLatestVersion_ValidatesWriterRepresentation(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        string subject = $"{topic}-value";
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        await registryClient.UpdateCompatibilityAsync(SchemaCompatibilityLevel.None, subject, cancellationToken);
        var v1 = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "object", "properties": { "legacy": { "type": "string" } }, "required": ["legacy"], "additionalProperties": false }"""
        };
        var v2 = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "object", "properties": { "current": { "type": "string" } }, "required": ["current"], "additionalProperties": false }""",
            RuleSet = new SchemaRuleSet
            {
                DomainRules =
                [
                    new SchemaRule
                    {
                        Name = "identity",
                        Kind = SchemaRuleKind.Transform,
                        Mode = SchemaRuleMode.Read,
                        Type = JsonataSchemaRegistryRuleHandler.RuleType,
                        Expr = "$"
                    }
                ]
            }
        };
        int writerId = await registryClient.RegisterSchemaAsync(subject, v1, cancellationToken);
        await registryClient.RegisterSchemaAsync(subject, v2, cancellationToken);
        var executor = new SchemaRegistryRuleExecutor([new JsonataSchemaRegistryRuleHandler()]);
        var validationOptions = new JsonSchemaValidationOptions
        {
            ValidatorFactory = new StreamingJsonSchemaValidatorFactory(registryClient),
            Mode = JsonSchemaValidationMode.Deserialize
        };
        await using var deserializer = new JsonSchemaRegistryDeserializer<System.Text.Json.JsonElement>(
            registryClient,
            SchemaRegistryRuleJsonContext.Default.JsonElement,
            validationOptions,
            new SchemaRegistryDeserializerConfig { UseLatestVersion = true },
            ruleExecutor: executor);
        ReadOnlySpan<byte> payload = """{"legacy":"value"}"""u8;
        byte[] wire = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(wire.AsSpan(1, 4), writerId);
        payload.CopyTo(wire.AsSpan(5));

        System.Text.Json.JsonElement result = deserializer.Deserialize(wire, CreateContext(topic));

        await Assert.That(result.GetProperty("legacy").GetString()).IsEqualTo("value");
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task RegisteredMigrationRules_UseLatestVersion_ExecutesUpgradePath(int latestCacheTtlSecs, CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        string subject = $"{topic}-value";
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl,
            LatestCacheTtlSecs = latestCacheTtlSecs
        });
        var v1 = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "string", "title": "MigrationV1" }"""
        };
        var v2 = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "string", "title": "MigrationV2" }""",
            RuleSet = new SchemaRuleSet
            {
                MigrationRules =
                [
                    new SchemaRule
                    {
                        Name = "append-version",
                        Kind = SchemaRuleKind.Transform,
                        Mode = SchemaRuleMode.Upgrade,
                        Type = AppendMigrationRuleHandler.RuleType
                    }
                ]
            }
        };
        int writerId = await registryClient.RegisterSchemaAsync(subject, v1, cancellationToken);
        await registryClient.RegisterSchemaAsync(subject, v2, cancellationToken);
        var calls = new ConcurrentQueue<string>();
        var executor = new SchemaRegistryRuleExecutor([new AppendMigrationRuleHandler(calls)]);
        await using var deserializer = SchemaRegistryDeserializer.Create(
            registryClient,
            static (ReadOnlyMemory<byte> payload, Schema _) => Encoding.UTF8.GetString(payload.Span),
            new SchemaRegistryDeserializerConfig { UseLatestVersion = true },
            ruleExecutor: executor);
        ReadOnlySpan<byte> payload = "payload"u8;
        byte[] wire = new byte[5 + payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(wire.AsSpan(1, 4), writerId);
        payload.CopyTo(wire.AsSpan(5));

        string result = deserializer.Deserialize(wire, CreateContext(topic));

        await Assert.That(result).IsEqualTo("payload|v2");
        await Assert.That(calls).IsEquivalentTo(["Upgrade:MigrationV1->MigrationV2"], StringComparer.Ordinal);

        for (int index = 0; index < 32; index++)
        {
            await Assert.That(deserializer.Deserialize(wire, CreateContext(topic))).IsEqualTo("payload|v2");
        }

#if !NATIVEAOT
        // NativeAOT retains the migration/payload checks above; private layout inspection is JIT-only.
        System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object runner = deserializer.GetType().GetField("_migrationRunner", flags)!.GetValue(deserializer)!;
        object plans = runner.GetType().GetField("_plans", flags)!.GetValue(runner)!;
        int oldest = (int)plans.GetType().GetField("_oldestEntry", flags)!.GetValue(plans)!;
        if (latestCacheTtlSecs == 0)
        {
            await Assert.That(oldest).IsEqualTo(-1);
        }
        else
        {
            var nodes = (Array)plans.GetType().GetField("_evictionNodes", flags)!.GetValue(plans)!;
            await Assert.That(oldest).IsGreaterThanOrEqualTo(0);
            object node = nodes.GetValue(oldest)!;
            await Assert.That((int)node.GetType().GetField("Next", flags)!.GetValue(node)!).IsEqualTo(-1);
        }
#endif
    }

    [Test]
    public async Task RegisteredDomainRules_ProduceAndConsume_RoundTrip(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        var calls = new ConcurrentQueue<string>();
        var ruleExecutor = new SchemaRegistryRuleExecutor(
        [
            new CelSchemaRegistryRuleHandler(),
            new XorRuleHandler("DOMAIN-XOR", 0x25, calls)
        ]);
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "string", "title": "DomainRulePayload" }""",
            RuleSet = new SchemaRuleSet
            {
                DomainRules =
                [
                    new SchemaRule
                    {
                        Name = "subject-condition",
                        Kind = SchemaRuleKind.Condition,
                        Mode = SchemaRuleMode.WriteRead,
                        Type = "CEL",
                        Expr = "subject == \"DomainRulePayload\""
                    },
                    CreateRule("domain-xor", "DOMAIN-XOR")
                ]
            }
        };

        await using var serializer = new SchemaRegistrySerializer<string>(
            registryClient,
            static (value, writer) =>
            {
                int byteCount = Encoding.UTF8.GetByteCount(value);
                Encoding.UTF8.GetBytes(value, writer.GetSpan(byteCount));
                writer.Advance(byteCount);
            },
            () => schema,
            subjectNameStrategy: SubjectNameStrategy.RecordName,
            ruleExecutor: ruleExecutor);
        await using var deserializer = SchemaRegistryDeserializer.Create(
            registryClient,
            static (ReadOnlyMemory<byte> payload, Schema _) => Encoding.UTF8.GetString(payload.Span),
            new SchemaRegistryDeserializerConfig
            {
                SubjectNameStrategy = SubjectNameStrategy.RecordName
            },
            ruleExecutor: ruleExecutor);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "domain-rule-payload"
        }, cancellationToken);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"schema-rule-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(deserializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string? consumed = null;
        await foreach (ConsumeResult<string, string> message in consumer.ConsumeAsync(cts.Token))
        {
            consumed = message.Value;
            break;
        }

        RegisteredSchema registered = await registryClient.GetSchemaBySubjectAsync("DomainRulePayload", cancellationToken: cancellationToken);
        Schema registeredById = await registryClient.GetSchemaAsync(registered.Id, cancellationToken);
        await Assert.That(consumed).IsEqualTo("domain-rule-payload");
        await Assert.That(registeredById.RuleSet!.DomainRules).Count().IsEqualTo(2);
        await Assert.That(calls).IsEquivalentTo([
            "Write:domain-xor",
            "Read:domain-xor"
        ], StringComparer.Ordinal);
    }

    [Test]
    public async Task RegisteredWriteRules_RegistryResolutionModes_JsonAvroAndProtobufExecute(CancellationToken cancellationToken)
    {
        string jsonTopic = await testInfra.CreateTestTopicAsync();
        string avroTopic = await testInfra.CreateTestTopicAsync();
        string protobufTopic = await testInfra.CreateTestTopicAsync();
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        var calls = new ConcurrentQueue<string>();
        var ruleExecutor = new SchemaRegistryRuleExecutor(
        [
            new XorRuleHandler("DOMAIN-XOR", 0x25, calls)
        ]);

        const string JsonSchemaText = """{ "type": "string", "title": "JsonWriteRule" }""";
        await registryClient.RegisterSchemaAsync(
            $"{jsonTopic}-value",
            CreateSchema(SchemaType.Json, JsonSchemaText),
            cancellationToken);
        await using var jsonSerializer = new JsonSchemaRegistrySerializer<string>(
            registryClient,
            JsonSchemaText,
            SchemaRegistryRuleJsonContext.Default.String,
            new JsonSchemaSerializerConfig
            {
                AutoRegisterSchemas = false,
                RuleExecutor = ruleExecutor
            });

        var jsonOutput = new ArrayBufferWriter<byte>();
        jsonSerializer.Serialize("json-payload", ref jsonOutput, CreateContext(jsonTopic));

        const string AvroSchemaText = """
            {
              "type": "record",
              "name": "AvroWriteRule",
              "namespace": "Dekaf.Tests.Integration",
              "fields": [{ "name": "value", "type": "string" }]
            }
            """;
        var avroSchema = (Avro.RecordSchema)AvroSchema.Parse(AvroSchemaText);
        await registryClient.RegisterSchemaAsync(
            $"{avroTopic}-value",
            CreateSchema(SchemaType.Avro, avroSchema.ToString()),
            cancellationToken);
        await using var avroSerializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registryClient,
            new AvroSerializerConfig
            {
                AutoRegisterSchemas = false,
                RuleExecutor = ruleExecutor
            });
        var record = new GenericRecord(avroSchema);
        record.Add("value", "avro-payload");

        await using IKafkaProducer<string, GenericRecord> avroProducer = await Kafka.CreateProducer<string, GenericRecord>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(avroSerializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await avroProducer.ProduceAsync(new ProducerMessage<string, GenericRecord>
        {
            Topic = avroTopic,
            Key = "key",
            Value = record
        }, cancellationToken);

        await using var latestAvroSerializer = new AvroSchemaRegistrySerializer<GenericRecord>(
            registryClient,
            new AvroSerializerConfig
            {
                UseLatestVersion = true,
                RuleExecutor = ruleExecutor
            });
        var latestAvroOutput = new ArrayBufferWriter<byte>();
        latestAvroSerializer.Serialize(record, ref latestAvroOutput, CreateContext(avroTopic));

        await registryClient.RegisterSchemaAsync(
            $"{protobufTopic}-value",
            CreateSchema(
                SchemaType.Protobuf,
                SchemaRuleMessage.Descriptor.File.SerializedData.ToBase64()), cancellationToken);
        await using var protobufSerializer = new ProtobufSchemaRegistrySerializer<SchemaRuleMessage>(
            registryClient,
            new ProtobufSerializerConfig
            {
                RuleExecutor = ruleExecutor
            });
        var protobufOutput = new ArrayBufferWriter<byte>();
        protobufSerializer.Serialize(
            new SchemaRuleMessage { Value = "protobuf-payload" },
            ref protobufOutput,
            CreateContext(protobufTopic));

        await Assert.That(calls).IsEquivalentTo([
            "Write:domain-xor",
            "Write:domain-xor",
            "Write:domain-xor",
            "Write:domain-xor"
        ], StringComparer.Ordinal);
    }

    [Test]
    public async Task RegisteredJsonInlineRules_ProduceConsumeAndRejectInvalidPayload(CancellationToken cancellationToken)
    {
        const string SchemaText = """
            {
              "type": "object",
              "properties": {
                "name": {
                  "type": "string",
                  "confluent:rules": [{ "name": "nameRequired", "expr": "size(this) > 0" }]
                }
              }
            }
            """;
        string topic = await testInfra.CreateTestTopicAsync();
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        await registryClient.RegisterSchemaAsync($"{topic}-value", new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = SchemaText
        }, cancellationToken);
        var validationOptions = new JsonSchemaValidationOptions
        {
            ValidatorFactory = new StreamingJsonSchemaValidatorFactory(registryClient),
            Mode = JsonSchemaValidationMode.None,
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };
        await using var serializer = new JsonSchemaRegistrySerializer<InlineValidationPayload>(
            registryClient,
            SchemaText,
            SchemaRegistryRuleJsonContext.Default.InlineValidationPayload,
            validationOptions,
            autoRegisterSchemas: false);
        await using var deserializer = new JsonSchemaRegistryDeserializer<InlineValidationPayload>(
            registryClient,
            SchemaRegistryRuleJsonContext.Default.InlineValidationPayload,
            validationOptions);
        SerializationContext context = CreateContext(topic);
        var invalid = new ArrayBufferWriter<byte>();
        Assert.Throws<ValidationRulesFailedException>(
            () => serializer.Serialize(new InlineValidationPayload(string.Empty), ref invalid, context));

        await using IKafkaProducer<string, InlineValidationPayload> producer = await Kafka.CreateProducer<string, InlineValidationPayload>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .BuildAsync(cancellationToken);
        await Assert.That(async () => await producer.ProduceAsync(
            new ProducerMessage<string, InlineValidationPayload>
            {
                Topic = topic,
                Key = "invalid",
                Value = new InlineValidationPayload(string.Empty)
            }))
            .Throws<ValidationRulesFailedException>();
        await producer.ProduceAsync(new ProducerMessage<string, InlineValidationPayload>
        {
            Topic = topic,
            Key = "key",
            Value = new InlineValidationPayload("valid")
        }, cancellationToken);

        await using IKafkaConsumer<string, InlineValidationPayload> consumer = await Kafka.CreateConsumer<string, InlineValidationPayload>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"inline-validation-{Guid.NewGuid():N}")
            .WithValueDeserializer(deserializer)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        InlineValidationPayload? consumed = null;
        await foreach (ConsumeResult<string, InlineValidationPayload> message in consumer.ConsumeAsync(timeout.Token))
        {
            consumed = message.Value;
            break;
        }

        await Assert.That(consumed).IsEqualTo(new InlineValidationPayload("valid"));
    }

    [Test]
    public async Task RegisteredProtobufInlineRules_ProduceConsumeAndRejectInvalidPayload(CancellationToken cancellationToken)
    {
        string topic = await testInfra.CreateTestTopicAsync();
        using var registryClient = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl
        });
        await registryClient.RegisterSchemaAsync($"{topic}-value", new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = ProtobufInlineValidationMessage.Descriptor.File.SerializedData.ToBase64()
        }, cancellationToken);
        var serializerConfig = new ProtobufSerializerConfig
        {
            AutoRegisterSchemas = false,
            UseSchemaReferences = false,
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };
        var deserializerConfig = new ProtobufDeserializerConfig
        {
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<ProtobufInlineValidationMessage>(
            registryClient,
            serializerConfig);
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<ProtobufInlineValidationMessage>(
            registryClient,
            deserializerConfig);
        SerializationContext context = CreateContext(topic);
        var invalid = new ArrayBufferWriter<byte>();
        Assert.Throws<ValidationRulesFailedException>(() => serializer.Serialize(
            new ProtobufInlineValidationMessage { Value = 0 },
            ref invalid,
            context));

        await using IKafkaProducer<string, ProtobufInlineValidationMessage> producer = await Kafka.CreateProducer<string, ProtobufInlineValidationMessage>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithValueSerializer(serializer)
            .BuildAsync(cancellationToken);
        await Assert.That(async () => await producer.ProduceAsync(
            new ProducerMessage<string, ProtobufInlineValidationMessage>
            {
                Topic = topic,
                Key = "invalid",
                Value = new ProtobufInlineValidationMessage { Value = 0 }
            }))
            .Throws<ValidationRulesFailedException>();
        await producer.ProduceAsync(new ProducerMessage<string, ProtobufInlineValidationMessage>
        {
            Topic = topic,
            Key = "valid",
            Value = new ProtobufInlineValidationMessage { Value = 7 }
        }, cancellationToken);

        await using IKafkaConsumer<string, ProtobufInlineValidationMessage> consumer = await Kafka.CreateConsumer<string, ProtobufInlineValidationMessage>()
            .WithBootstrapServers(testInfra.BootstrapServers)
            .WithGroupId($"protobuf-inline-validation-{Guid.NewGuid():N}")
            .WithValueDeserializer(deserializer)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ProtobufInlineValidationMessage? consumed = null;
        await foreach (ConsumeResult<string, ProtobufInlineValidationMessage> message in consumer.ConsumeAsync(timeout.Token))
        {
            consumed = message.Value;
            break;
        }

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value).IsEqualTo(7);
    }

    private static Schema CreateSchema(SchemaType schemaType, string schemaString)
    {
        return new()
        {
            SchemaType = schemaType,
            SchemaString = schemaString,
            RuleSet = new SchemaRuleSet
            {
                DomainRules = [CreateRule("domain-xor", "DOMAIN-XOR")]
            }
        };
    }

    internal sealed record InlineValidationPayload(string Name);

    private static SerializationContext CreateContext(string topic)
    {
        return new()
        {
            Topic = topic,
            Component = SerializationComponent.Value
        };
    }

    private static SchemaRule CreateRule(string name, string type)
    {
        return new()
        {
            Name = name,
            Kind = SchemaRuleKind.Transform,
            Mode = SchemaRuleMode.WriteRead,
            Type = type
        };
    }

    private sealed class XorRuleHandler(
        string type,
        byte mask,
        ConcurrentQueue<string> calls) : ISchemaRegistryRuleHandler
    {
        public string Type => type;

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            return Transform(payload, context);
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            return Transform(payload, context);
        }

        private ReadOnlyMemory<byte> Transform(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            calls.Enqueue($"{context.Direction}:{context.Rule.Name}");
            byte[] result = payload.ToArray();
            for (int i = 0; i < result.Length; i++)
            {
                result[i] ^= mask;
            }

            return result;
        }
    }

    private sealed class AppendMigrationRuleHandler(ConcurrentQueue<string> calls)
        : ISchemaRegistryRuleHandler
    {
        internal const string RuleType = "APPEND-MIGRATION";

        public string Type => RuleType;

        public ReadOnlyMemory<byte> TransformSerializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            return Transform(payload, context);
        }

        public ReadOnlyMemory<byte> TransformDeserializedPayload(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            return Transform(payload, context);
        }

        private ReadOnlyMemory<byte> Transform(
            ReadOnlyMemory<byte> payload,
            SchemaRegistryRuleHandlerContext context)
        {
            calls.Enqueue(
                $"{context.PayloadContext.RuleMode}:{GetTitle(context.PayloadContext.SourceSchema!)}->{GetTitle(context.PayloadContext.TargetSchema!)}");
            ReadOnlySpan<byte> suffix = "|v2"u8;
            byte[] result = new byte[payload.Length + suffix.Length];
            payload.Span.CopyTo(result);
            suffix.CopyTo(result.AsSpan(payload.Length));
            return result;
        }

        private static string GetTitle(Schema schema)
        {
            using var document = System.Text.Json.JsonDocument.Parse(schema.SchemaString);
            return document.RootElement.GetProperty("title").GetString()!;
        }
    }

    private sealed class CsfleTestRegistryClient(SchemaRegistryClient inner) : ISchemaRegistryClient
    {
        private readonly ConcurrentDictionary<string, Kek> _keks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(string Kek, string Subject, int Version, DekAlgorithm Algorithm), Dek> _deks = new();

        public int LatestCacheTtlSecs => inner.LatestCacheTtlSecs;

        public Task<int> RegisterSchemaAsync(
            string subject,
            Schema schema,
            CancellationToken cancellationToken = default)
        {
            return inner.RegisterSchemaAsync(subject, schema, cancellationToken);
        }

        public Task<Schema> GetSchemaAsync(int id, CancellationToken cancellationToken = default)
        {
            return inner.GetSchemaAsync(id, cancellationToken);
        }

        public Task<Schema> GetSchemaAsync(
            int id,
            string subject,
            CancellationToken cancellationToken = default)
        {
            return inner.GetSchemaAsync(id, subject, cancellationToken);
        }

        public Task<RegisteredSchema> GetSchemaBySubjectAsync(
            string subject,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            return inner.GetSchemaBySubjectAsync(subject, version, cancellationToken);
        }

        public Task<RegisteredSchema> LookupSchemaAsync(
            string subject,
            Schema schema,
            bool ignoreDeletedSchemas = true,
            bool normalize = false,
            CancellationToken cancellationToken = default)
        {
            return inner.LookupSchemaAsync(subject, schema, ignoreDeletedSchemas, normalize, cancellationToken);
        }

        public Task<int> GetOrRegisterSchemaAsync(
            string subject,
            Schema schema,
            CancellationToken cancellationToken = default)
        {
            return inner.GetOrRegisterSchemaAsync(subject, schema, cancellationToken);
        }

        public Task<IReadOnlyList<string>> GetAllSubjectsAsync(CancellationToken cancellationToken = default)
        {
            return inner.GetAllSubjectsAsync(cancellationToken);
        }

        public Task<IReadOnlyList<int>> GetVersionsAsync(
            string subject,
            CancellationToken cancellationToken = default)
        {
            return inner.GetVersionsAsync(subject, cancellationToken);
        }

        public Task<bool> IsCompatibleAsync(
            string subject,
            Schema schema,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            return inner.IsCompatibleAsync(subject, schema, version, cancellationToken);
        }

        public Task<IReadOnlyList<int>> DeleteSubjectAsync(
            string subject,
            bool permanent = false,
            CancellationToken cancellationToken = default)
        {
            return inner.DeleteSubjectAsync(subject, permanent, cancellationToken);
        }

        public bool KekDeleted
        {
            get; set;
        }

        public bool DekDeleted
        {
            get; set;
        }

        public int KeyRegistrationCount
        {
            get; private set;
        }

        public Task<Kek> RegisterKekAsync(
            RegisterKekRequest request,
            bool testSharing = false,
            CancellationToken cancellationToken = default)
        {
            KeyRegistrationCount++;
            var kek = new Kek
            {
                Name = request.Name,
                KmsType = request.KmsType,
                KmsKeyId = request.KmsKeyId,
                KmsProps = request.KmsProps,
                Shared = request.Shared ?? false
            };
            _keks[kek.Name] = kek;
            return Task.FromResult(kek);
        }

        public Task<Kek> GetKekAsync(
            string name,
            bool deleted = false,
            CancellationToken cancellationToken = default)
        {
            return _keks.TryGetValue(name, out Kek? kek) && (deleted || !KekDeleted)
                ? Task.FromResult(kek)
                : Task.FromException<Kek>(new SchemaRegistryException(40470, $"KEK '{name}' not found"));
        }

        public Task<Dek> RegisterDekAsync(
            string kekName,
            RegisterDekRequest request,
            CancellationToken cancellationToken = default)
        {
            KeyRegistrationCount++;
            DekAlgorithm algorithm = request.Algorithm ?? DekAlgorithm.Aes256Gcm;
            bool shared = _keks[kekName].Shared;
            if (shared && request.EncryptedKeyMaterial is not null)
            {
                throw new InvalidOperationException("Server-managed DEKs must omit encrypted key material.");
            }

            var dek = new Dek
            {
                KekName = kekName,
                Subject = request.Subject,
                Version = request.Version ?? 1,
                Algorithm = algorithm,
                EncryptedKeyMaterial = request.EncryptedKeyMaterial,
                KeyMaterial = shared
                    ? Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(
                        algorithm == DekAlgorithm.Aes256Siv ? 64 : 32))
                    : null,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            _deks[(kekName, request.Subject, dek.Version, algorithm)] = dek;
            return Task.FromResult(dek);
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
            if (version == -1)
            {
                version = _deks.Keys
                    .Where(key => key.Kek == kekName && key.Subject == subject && key.Algorithm == algorithm)
                    .Select(key => key.Version)
                    .DefaultIfEmpty(1)
                    .Max();
            }

            return _deks.TryGetValue((kekName, subject, version, algorithm), out Dek? dek) && (deleted || !DekDeleted)
                ? Task.FromResult(dek)
                : Task.FromException<Dek>(new SchemaRegistryException(40471, $"DEK version '{version}' for '{subject}' not found"));
        }

        public void Dispose()
        {
            inner.Dispose();
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
[JsonSerializable(typeof(SchemaRegistryRuleIntegrationTests.InlineValidationPayload))]
internal sealed partial class SchemaRegistryRuleJsonContext : JsonSerializerContext;
