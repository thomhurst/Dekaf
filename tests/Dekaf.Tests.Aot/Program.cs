using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Serialization;
using Avro.Specific;
using Dekaf;
using Dekaf.Compression;
using Dekaf.Compression.Brotli;
using Dekaf.Compression.Lz4;
using Dekaf.Compression.Snappy;
using Dekaf.Compression.Zstd;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.SchemaRegistry.Json;
using Dekaf.SchemaRegistry.Kms.AliCloud;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Security.Sasl;
using Dekaf.Serialization;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using AvroSchema = Avro.Schema;
using DekafJsonSerializer = Dekaf.Serialization.Json.JsonSerializer<AotPayload>;

await AotSmoke.RunAsync();

internal static class AotSmoke
{
    private static readonly SerializationContext s_valueContext = new()
    {
        Topic = "aot-topic",
        Component = SerializationComponent.Value
    };

    private static readonly SerializationContext s_pocoValueContext = new()
    {
        Topic = "aot-poco-topic",
        Component = SerializationComponent.Value
    };

    public static async Task RunAsync()
    {
        PackedEpochSmoke.Run();
        StreamsSmoke.Run();
        RunCompressionSmoke();
        RunJsonSmoke();
        await SchemaIdRoutingSmoke.RunAsync();
        RunSchemaRegistryHttpPipelineConstructionSmoke();
        await RunSchemaRegistrySmokeAsync();
        await RunSchemaRegistryGuidSmokeAsync();
        await RunSchemaRegistryCompatibilitySmokeAsync();
        await RunSchemaRegistryAssociationSmokeAsync();
        await RunSchemaRegistryPackageSmokeAsync();
        await RunAliCloudKmsSmokeAsync();
        await RunCoreSmokeAsync();
    }

    private static async Task RunAliCloudKmsSmokeAsync()
    {
        var factory = new AotAliCloudKmsClientFactory();
        var provider = new AliCloudKmsProvider(factory);
        var reference = new SchemaRegistryKmsKeyReference
        {
            KmsType = AliCloudKmsProvider.DefaultType,
            KmsKeyId = "alicloud-kms://cn-chengdu/alias%2Faot"
        };
        byte[] plaintext = new byte[] { 1, 2, 3 };

        byte[] wrapped = await provider.WrapKeyAsync(plaintext, reference);
        byte[] unwrapped = await provider.UnwrapKeyAsync(wrapped, reference);

        Require(unwrapped.AsSpan().SequenceEqual(plaintext), "AliCloud KMS provider AOT round-trip failed.");

        // Root the SDK-backed path. Live I/O remains explicitly gated.
        string? liveKeyUri = Environment.GetEnvironmentVariable("DEKAF_ALICLOUD_KMS_KEY_URI");
        if (!string.IsNullOrWhiteSpace(liveKeyUri))
        {
            var liveProvider = new AliCloudKmsProvider();
            var liveReference = new SchemaRegistryKmsKeyReference
            {
                KmsType = AliCloudKmsProvider.DefaultType,
                KmsKeyId = liveKeyUri
            };
            byte[] liveWrapped = await liveProvider.WrapKeyAsync(plaintext, liveReference);
            byte[] liveUnwrapped = await liveProvider.UnwrapKeyAsync(liveWrapped, liveReference);
            Require(liveUnwrapped.AsSpan().SequenceEqual(plaintext), "Live AliCloud KMS AOT round-trip failed.");
        }
    }

    private static void RunSchemaRegistryHttpPipelineConstructionSmoke()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Dekaf NativeAOT Schema Registry CA",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using X509Certificate2 certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        using var defaultPipeline = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = "https://schema-registry.example.test",
            Tls = new SchemaRegistryTlsConfig
            {
                CaCertificatePem = certificate.ExportCertificatePem()
            }
        });
        using var factoryPipeline = new SchemaRegistryClient(
            new SchemaRegistryConfig { Url = "https://schema-registry.example.test" },
            static () => new CompatibilityConfigurationHandler());
    }

    private static async Task RunCoreSmokeAsync()
    {
        using var rsa = RSA.Create(2048);
        using var provider = new OAuthBearerTokenProvider(CreateJwtBearerConfig(rsa), CreateHttpClient());

        OAuthBearerToken token = await provider.GetTokenAsync(CancellationToken.None);
        Require(token.TokenValue == "access-token", "OAuth token value mismatch.");
        Require(token.PrincipalName == "aot-principal", "OAuth principal mismatch.");

        var headers = Headers.Create("aot", "ok");
        Require(headers.Count == 1, "Header smoke failed.");
        Require(headers[0].Key == "aot", "Header key mismatch.");
    }

    private static void RunCompressionSmoke()
    {
        ReadOnlyMemory<byte> payload = Encoding.UTF8.GetBytes("NativeAOT compression smoke payload");
        ICompressionCodec[] codecs =
        [
            new BrotliCompressionCodec(),
            new Lz4CompressionCodec(),
            new SnappyCompressionCodec(),
            new ZstdCompressionCodec()
        ];

        foreach (ICompressionCodec codec in codecs)
        {
            var compressed = new ArrayBufferWriter<byte>();
            codec.Compress(new ReadOnlySequence<byte>(payload), compressed);

            var decompressed = new ArrayBufferWriter<byte>();
            codec.Decompress(new ReadOnlySequence<byte>(compressed.WrittenMemory), decompressed);

            Require(decompressed.WrittenSpan.SequenceEqual(payload.Span),
                $"{codec.Type} compression round-trip failed.");
        }
    }

    private static void RunJsonSmoke()
    {
        var serializer = new DekafJsonSerializer(AotJsonContext.Default.AotPayload);
        var payload = new AotPayload(7, "json");
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(payload, ref buffer, s_valueContext);

        AotPayload roundTrip = serializer.Deserialize(buffer.WrittenMemory, s_valueContext);
        Require(roundTrip == payload, "JSON serializer round-trip failed.");
    }

    private static async Task RunSchemaRegistrySmokeAsync()
    {
        using var registry = new InMemorySchemaRegistry();
        var payload = new AotPayload(8, "schema-registry");
        var buffer = new ArrayBufferWriter<byte>();
        var validation = new JsonSchemaValidationOptions
        {
            ValidatorFactory = new StreamingJsonSchemaValidatorFactory(registry),
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };

        await using var serializer = new JsonSchemaRegistrySerializer<AotPayload>(
            registry,
            AotPayloadJsonSchema,
            AotJsonContext.Default.AotPayload,
            validation);
        await using var deserializer = new JsonSchemaRegistryDeserializer<AotPayload>(
            registry,
            AotJsonContext.Default.AotPayload,
            validation);

        serializer.Serialize(payload, ref buffer, s_valueContext);

        AotPayload roundTrip = deserializer.Deserialize(buffer.WrittenMemory, s_valueContext);
        Require(roundTrip == payload, "Schema Registry JSON round-trip failed.");

        var headerContext = new SerializationContext
        {
            Topic = "aot-json-header-topic",
            Component = SerializationComponent.Value,
            Headers = new Headers(1)
        };
        var headerConfig = new JsonSchemaSerializerConfig
        {
            SchemaIdStrategy = SchemaIdSerializerStrategy.Header
        };
        await using var headerSerializer = new JsonSchemaRegistrySerializer<AotPayload>(
            registry,
            AotPayloadJsonSchema,
            AotJsonContext.Default.AotPayload,
            headerConfig);
        await using var headerDeserializer = new JsonSchemaRegistryDeserializer<AotPayload>(
            registry,
            AotJsonContext.Default.AotPayload,
            new SchemaRegistryDeserializerConfig
            {
                SchemaIdStrategy = SchemaIdDeserializerStrategy.Header
            });
        await headerSerializer.PrepareAsync(headerContext.Topic, payload);

        buffer.Clear();
        headerSerializer.Serialize(payload, ref buffer, headerContext);

        Require(headerContext.Headers.Count == 1, "Schema Registry JSON GUID header missing.");
        AotPayload headerRoundTrip = headerDeserializer.Deserialize(buffer.WrittenMemory, headerContext);
        Require(headerRoundTrip == payload, "Schema Registry JSON GUID round-trip failed.");
    }

    private static async Task RunSchemaRegistryCompatibilitySmokeAsync()
    {
        using var handler = new CompatibilityConfigurationHandler();
        using var registry = new SchemaRegistryClient(
            new SchemaRegistryConfig { Url = "https://schema-registry.example.test" },
            handler);

        SchemaCompatibilityLevel current = await registry.GetCompatibilityAsync();
        SchemaCompatibilityLevel updated = await registry.UpdateCompatibilityAsync(
            SchemaCompatibilityLevel.FullTransitive,
            "aot/value");

        Require(current == SchemaCompatibilityLevel.Backward, "Compatibility GET smoke failed.");
        Require(updated == SchemaCompatibilityLevel.FullTransitive, "Compatibility PUT smoke failed.");
        Require(handler.RequestCount == 2, "Compatibility request count mismatch.");
    }

    private static async Task RunSchemaRegistryAssociationSmokeAsync()
    {
        using var handler = new AssociationHandler();
        using var registry = new SchemaRegistryClient(
            new SchemaRegistryConfig { Url = "https://schema-registry.example.test" },
            handler);
        var request = new AssociationCreateOrUpdateRequest
        {
            ResourceName = "aot-topic",
            ResourceNamespace = "lkc-aot",
            ResourceId = "lkc-aot:aot-topic",
            ResourceType = "topic",
            Associations =
            [
                new AssociationCreateOrUpdateInfo
                {
                    Subject = "aot-topic-value",
                    AssociationType = "value",
                    Lifecycle = "STRONG",
                    Schema = new Schema
                    {
                        SchemaString = AotPayloadJsonSchema,
                        SchemaType = SchemaType.Json
                    }
                }
            ]
        };

        AssociationResponse created = await registry.CreateAssociationAsync(request);
        IReadOnlyList<Association> found = await registry.GetAssociationsByResourceNameAsync(
            "aot-topic",
            "lkc-aot",
            associationTypes: ["value"]);
        await registry.DeleteAssociationsAsync(
            "lkc-aot:aot-topic",
            associationTypes: ["value"],
            cascadeLifecycle: true);

        Require(created.Associations.Count == 1, "Association create smoke failed.");
        Require(created.Associations[0].Schema?.SchemaType == SchemaType.Json,
            "Association schema mapping smoke failed.");
        Require(found.Count == 1, "Association list smoke failed.");
        Require(handler.RequestCount == 3, "Association request count mismatch.");
    }

    private static async Task RunSchemaRegistryGuidSmokeAsync()
    {
        using var handler = new GuidSchemaHandler();
        using var registry = new SchemaRegistryClient(
            new SchemaRegistryConfig { Url = "https://schema-registry.example.test" },
            handler);

        Schema schema = await registry.GetSchemaByGuidAsync(
            "{01234567-89ab-cdef-0123-456789abcdef}",
            "serialized");

        Require(handler.RequestCount == 1, "Schema GUID request count mismatch.");
        Require(schema.SchemaType == SchemaType.Json, "Schema GUID type mismatch.");
        Require(schema.Metadata?.Properties?["owner"] == "aot", "Schema GUID metadata mismatch.");
    }

    private static async Task RunSchemaRegistryPackageSmokeAsync()
    {
        var avroSerializerConfig = new AvroSerializerConfig { AutoRegisterSchemas = false };
        var avroDeserializerConfig = new AvroDeserializerConfig();
        var protobufSerializerConfig = new ProtobufSerializerConfig
        {
            AutoRegisterSchemas = false,
            UseSchemaReferences = false
        };
        var protobufDeserializerConfig = new ProtobufDeserializerConfig
        {
            SkipSchemaValidation = true
        };

        Require(!avroSerializerConfig.AutoRegisterSchemas, "Avro config smoke failed.");
        Require(avroDeserializerConfig.ReaderSchema is null, "Avro deserializer config smoke failed.");
        Require(!protobufSerializerConfig.AutoRegisterSchemas, "Protobuf config smoke failed.");
        Require(protobufDeserializerConfig.SkipSchemaValidation, "Protobuf deserializer config smoke failed.");

        using var avroRegistry = new InMemorySchemaRegistry();
        using var protobufRegistry = new InMemorySchemaRegistry();
        using var builderRegistry = new InMemorySchemaRegistry();

        await RunAvroSchemaRegistryPackageSmokeAsync(avroRegistry);
        await RunProtobufSchemaRegistryPackageSmokeAsync(protobufRegistry);
        RunSchemaRegistryBuilderExtensionSmoke(builderRegistry);
    }

    private static async Task RunAvroSchemaRegistryPackageSmokeAsync(InMemorySchemaRegistry registry)
    {
        RequireInterfaceTypedAvroSerializerRejected(registry);

        await using var serializer = new AvroSchemaRegistrySerializer<AotAvroRecord>(registry);
        await using var deserializer = new AvroSchemaRegistryDeserializer<AotAvroRecord>(registry);

        var payload = new AotAvroRecord { Id = 9, Name = "avro" };
        var buffer = new ArrayBufferWriter<byte>();

        await serializer.WarmupAsync(s_valueContext.Topic, payload);
        serializer.Serialize(payload, ref buffer, s_valueContext);

        AotAvroRecord roundTrip = deserializer.Deserialize(buffer.WrittenMemory, s_valueContext);
        Require(roundTrip.Id == payload.Id, "Avro Schema Registry ID mismatch.");
        Require(roundTrip.Name == payload.Name, "Avro Schema Registry name mismatch.");

        await using AvroPocoSchemaRegistrySerializer<AotAvroPoco, AotAvroPoco.AvroCodec> pocoSerializer = AotAvroPoco.CreateAvroSerializer(registry);
        await using AvroPocoSchemaRegistryDeserializer<AotAvroPoco, AotAvroPoco.AvroCodec> pocoDeserializer = AotAvroPoco.CreateAvroDeserializer(registry);
        var poco = new AotAvroPoco { Id = 12, Name = "poco", Amount = 34.56m };
        var pocoBuffer = new ArrayBufferWriter<byte>();

        await pocoSerializer.WarmupAsync(s_pocoValueContext.Topic);
        pocoSerializer.Serialize(poco, ref pocoBuffer, s_pocoValueContext);

        AotAvroPoco pocoRoundTrip = pocoDeserializer.Deserialize(pocoBuffer.WrittenMemory, s_pocoValueContext);
        Require(pocoRoundTrip.Id == poco.Id, "POCO Avro Schema Registry ID mismatch.");
        Require(pocoRoundTrip.Name == poco.Name, "POCO Avro Schema Registry name mismatch.");
        Require(pocoRoundTrip.Amount == poco.Amount, "POCO Avro Schema Registry decimal mismatch.");
    }

    private static void RequireInterfaceTypedAvroSerializerRejected(InMemorySchemaRegistry registry)
    {
        try
        {
            _ = new AvroSchemaRegistrySerializer<ISpecificRecord>(registry);
        }
        catch (NotSupportedException)
        {
            return;
        }

        throw new InvalidOperationException(
            "Interface-typed Avro serialization must reject trimming-unsafe runtime type discovery.");
    }

    private static async Task RunProtobufSchemaRegistryPackageSmokeAsync(InMemorySchemaRegistry registry)
    {
        var serializerConfig = new ProtobufSerializerConfig
        {
            ValidationRulesExecution = ValidationRulesExecution.BeforeDomainRules
        };
        var deserializerConfig = new ProtobufDeserializerConfig
        {
            ValidationRulesExecution = ValidationRulesExecution.AfterDomainRules
        };
        await using var serializer = new ProtobufSchemaRegistrySerializer<AotProtobufMessage>(
            registry,
            serializerConfig);
        await using var deserializer = new ProtobufSchemaRegistryDeserializer<AotProtobufMessage>(
            registry,
            deserializerConfig);

        var payload = new AotProtobufMessage { Id = 10, Name = "protobuf", Value = 11.5 };
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(payload, ref buffer, s_valueContext);

        AotProtobufMessage roundTrip = deserializer.Deserialize(buffer.WrittenMemory, s_valueContext);
        Require(roundTrip.Id == payload.Id, "Protobuf Schema Registry ID mismatch.");
        Require(roundTrip.Name == payload.Name, "Protobuf Schema Registry name mismatch.");
        Require(Math.Abs(roundTrip.Value - payload.Value) < 0.0001, "Protobuf Schema Registry value mismatch.");

        bool invalidRejected = false;
        try
        {
            serializer.Serialize(
                new AotProtobufMessage { Id = 0, Name = "invalid" },
                ref buffer,
                s_valueContext);
        }
        catch (ValidationRulesFailedException)
        {
            invalidRejected = true;
        }

        Require(invalidRejected, "Protobuf inline validation NativeAOT smoke failed.");
    }

    private static void RunSchemaRegistryBuilderExtensionSmoke(InMemorySchemaRegistry registry)
    {
        ProducerBuilder<string, AotAvroRecord> avroProducer = Kafka.CreateProducer<string, AotAvroRecord>()
            .UseAvroSchemaRegistry(registry);
        ProducerBuilder<AotAvroRecord, string> avroKeyProducer = Kafka.CreateProducer<AotAvroRecord, string>()
            .UseAvroSchemaRegistryKey(registry);
        ConsumerBuilder<string, AotAvroRecord> avroConsumer = Kafka.CreateConsumer<string, AotAvroRecord>()
            .UseAvroSchemaRegistry(registry);
        ConsumerBuilder<AotAvroRecord, string> avroKeyConsumer = Kafka.CreateConsumer<AotAvroRecord, string>()
            .UseAvroSchemaRegistryKey(registry);
        ProducerBuilder<string, AotAvroPoco> pocoProducer = Kafka.CreateProducer<string, AotAvroPoco>()
            .UseAvroPocoSchemaRegistry(registry);
        ConsumerBuilder<string, AotAvroPoco> pocoConsumer = Kafka.CreateConsumer<string, AotAvroPoco>()
            .UseAvroPocoSchemaRegistry(registry);
        ProducerBuilder<string, AotPayload> jsonProducer = Kafka.CreateProducer<string, AotPayload>()
            .UseJsonSchemaRegistry(
                registry,
                AotPayloadJsonSchema,
                AotJsonContext.Default.AotPayload,
                new JsonSchemaSerializerConfig { UseSchemaId = 1 });
        ConsumerBuilder<string, AotPayload> jsonConsumer = Kafka.CreateConsumer<string, AotPayload>()
            .UseJsonSchemaRegistry(
                registry,
                AotJsonContext.Default.AotPayload,
                new SchemaRegistryDeserializerConfig
                {
                    SchemaIdStrategy = SchemaIdDeserializerStrategy.Dual
                });

        ProducerBuilder<string, AotProtobufMessage> protobufProducer = Kafka.CreateProducer<string, AotProtobufMessage>()
            .UseProtobufSchemaRegistry(registry);
        ProducerBuilder<AotProtobufMessage, AotProtobufMessage> protobufKeyValueProducer = Kafka.CreateProducer<AotProtobufMessage, AotProtobufMessage>()
            .UseProtobufSchemaRegistryForKeyAndValue(registry);
        ConsumerBuilder<string, AotProtobufMessage> protobufConsumer = Kafka.CreateConsumer<string, AotProtobufMessage>()
            .UseProtobufSchemaRegistry(registry);
        ConsumerBuilder<AotProtobufMessage, AotProtobufMessage> protobufKeyValueConsumer = Kafka.CreateConsumer<AotProtobufMessage, AotProtobufMessage>()
            .UseProtobufSchemaRegistryForKeyAndValue(registry);

        GC.KeepAlive(avroProducer);
        GC.KeepAlive(avroKeyProducer);
        GC.KeepAlive(avroConsumer);
        GC.KeepAlive(avroKeyConsumer);
        GC.KeepAlive(pocoProducer);
        GC.KeepAlive(pocoConsumer);
        GC.KeepAlive(jsonProducer);
        GC.KeepAlive(jsonConsumer);
        GC.KeepAlive(protobufProducer);
        GC.KeepAlive(protobufKeyValueProducer);
        GC.KeepAlive(protobufConsumer);
        GC.KeepAlive(protobufKeyValueConsumer);
    }

    private static OAuthBearerConfig CreateJwtBearerConfig(RSA rsa)
    {
        return new()
        {
            GrantType = OAuthBearerGrantType.JwtBearer,
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = "aot-client",
            Scope = "kafka:produce",
            JwtBearer = new OAuthBearerJwtBearerOptions
            {
                TokenEndpoint = "https://auth.example.test/token",
                ClientId = "aot-client",
                PrivateKey = rsa,
                Audience = "kafka",
                Scopes = new List<string> { "kafka:produce" },
                AdditionalClaims = new Dictionary<string, object?>
                {
                    ["tenant"] = "aot",
                    ["enabled"] = true,
                    ["metadata"] = new Dictionary<string, object?>
                    {
                        ["region"] = "test"
                    }
                }
            }
        };
    }

    private static HttpClient CreateHttpClient()
    {
        return new(new TokenEndpointHandler())
        {
            BaseAddress = new Uri("https://auth.example.test/")
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class TokenEndpointHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Require(body.Contains("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer", StringComparison.Ordinal),
                "JWT bearer grant type missing.");
            Require(body.Contains("assertion=", StringComparison.Ordinal), "JWT assertion missing.");

            const string Json = """{"access_token":"access-token","expires_in":3600,"sub":"aot-principal"}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Json, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class CompatibilityConfigurationHandler : HttpMessageHandler
    {
        internal int RequestCount
        {
            get; private set;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            if (RequestCount == 1)
            {
                Require(request.Method == HttpMethod.Get, "Compatibility GET method mismatch.");
                Require(request.RequestUri!.AbsolutePath == "/config", "Compatibility GET path mismatch.");
                return JsonResponse("""{ "compatibilityLevel": "BACKWARD" }""");
            }

            Require(request.Method == HttpMethod.Put, "Compatibility PUT method mismatch.");
            Require(
                request.RequestUri!.AbsolutePath == "/config/aot%2Fvalue",
                "Compatibility PUT path mismatch.");
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Require(body.Contains("\"compatibility\":\"FULL_TRANSITIVE\"", StringComparison.Ordinal),
                "Compatibility PUT body mismatch.");
            return JsonResponse("""{ "compatibility": "FULL_TRANSITIVE" }""");
        }

        private static HttpResponseMessage JsonResponse(string json)
        {
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class AssociationHandler : HttpMessageHandler
    {
        internal int RequestCount
        {
            get; private set;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            if (RequestCount == 1)
            {
                Require(request.Method == HttpMethod.Post, "Association POST method mismatch.");
                string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                Require(body.Contains("\"schemaType\":\"JSON\"", StringComparison.Ordinal),
                    "Association schema body mismatch.");
                return JsonResponse("""
                    {
                      "resourceName": "aot-topic",
                      "resourceNamespace": "lkc-aot",
                      "resourceId": "lkc-aot:aot-topic",
                      "resourceType": "topic",
                      "associations": [
                        {
                          "subject": "aot-topic-value",
                          "associationType": "value",
                          "lifecycle": "STRONG",
                          "frozen": false,
                          "schema": {
                            "schema": "{}",
                            "schemaType": "JSON"
                          }
                        }
                      ]
                    }
                    """);
            }

            if (RequestCount == 2)
            {
                Require(request.Method == HttpMethod.Get, "Association GET method mismatch.");
                return JsonResponse("""
                    [
                      {
                        "subject": "aot-topic-value",
                        "guid": "guid-aot",
                        "resourceName": "aot-topic",
                        "resourceNamespace": "lkc-aot",
                        "resourceId": "lkc-aot:aot-topic",
                        "resourceType": "topic",
                        "associationType": "value",
                        "lifecycle": "STRONG",
                        "frozen": false
                      }
                    ]
                    """);
            }

            Require(request.Method == HttpMethod.Delete, "Association DELETE method mismatch.");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        private static HttpResponseMessage JsonResponse(string json)
        {
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class GuidSchemaHandler : HttpMessageHandler
    {
        internal int RequestCount
        {
            get; private set;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            Require(request.Method == HttpMethod.Get, "Schema GUID method mismatch.");
            Require(
                request.RequestUri!.PathAndQuery ==
                "/schemas/guids/01234567-89ab-cdef-0123-456789abcdef?format=serialized",
                "Schema GUID path mismatch.");
            Require(
                request.Headers.GetValues("Confluent-Accept-Unknown-Properties").Single() == "true",
                "Schema GUID extended-properties header mismatch.");

            return Task.FromResult(JsonResponse());
        }

        private static HttpResponseMessage JsonResponse()
        {
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{ "schema": "{}", "schemaType": "JSON", "metadata": { "properties": { "owner": "aot" } } }""",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    private const string AotPayloadJsonSchema = """
        {
          "type": "object",
          "confluent:rules": [{ "name": "positiveId", "expr": "this.id > 0" }],
          "properties": {
            "id": { "type": "integer" },
            "name": {
              "type": "string",
              "confluent:rules": [{ "name": "nameRequired", "expr": "size(this) > 0" }]
            }
          },
          "required": [ "id", "name" ]
        }
        """;

    private sealed class InMemorySchemaRegistry : ISchemaRegistryClient, ISchemaRegistryCache
    {
        private readonly Dictionary<int, Schema> _schemasById = [];
        private readonly Dictionary<(Guid Guid, string? Format), Schema> _schemasByGuid = [];
        private readonly Dictionary<string, RegisteredSchema> _schemasBySubject = new(StringComparer.Ordinal);
        private int _nextId = 1;

        public Task<int> RegisterSchemaAsync(
            string subject,
            Schema schema,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_schemasBySubject.TryGetValue(subject, out RegisteredSchema? existing))
            {
                return Task.FromResult(existing.Id);
            }

            int id = _nextId++;
            Guid guid = GuidFromId(id);
            var registered = new RegisteredSchema
            {
                Id = id,
                Guid = guid.ToString(),
                Subject = subject,
                Version = 1,
                Schema = schema
            };
            _schemasBySubject[subject] = registered;
            _schemasById[id] = schema;
            _schemasByGuid[(guid, null)] = schema;

            return Task.FromResult(id);
        }

        public Task<Schema> GetSchemaAsync(int id, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_schemasById[id]);
        }

        public Task<Schema> GetSchemaByGuidAsync(
            string guid,
            string? format = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parsedGuid = Guid.Parse(guid);
            if (_schemasByGuid.TryGetValue((parsedGuid, format), out Schema? cached))
            {
                return Task.FromResult(cached);
            }

            Schema schema = _schemasByGuid[(parsedGuid, null)];
            _schemasByGuid[(parsedGuid, format)] = schema;
            return Task.FromResult(schema);
        }

        public Task<Schema> GetSchemaAsync(
            int id,
            string subject,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RegisteredSchema registered = _schemasBySubject[subject];
            if (registered.Id != id)
            {
                throw new KeyNotFoundException($"Schema {id} is not registered under subject '{subject}'.");
            }

            return Task.FromResult(registered.Schema);
        }

        public Task<RegisteredSchema> GetSchemaBySubjectAsync(
            string subject,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_schemasBySubject[subject]);
        }

        public Task<RegisteredSchema> LookupSchemaAsync(
            string subject,
            Schema schema,
            bool ignoreDeletedSchemas = true,
            bool normalize = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RegisteredSchema registered = _schemasBySubject[subject];
            if (registered.Schema.SchemaType != schema.SchemaType
                || !string.Equals(registered.Schema.SchemaString, schema.SchemaString, StringComparison.Ordinal))
            {
                throw new KeyNotFoundException($"Schema is not registered under subject '{subject}'.");
            }

            return Task.FromResult(registered);
        }

        public Task<int> GetOrRegisterSchemaAsync(
            string subject,
            Schema schema,
            CancellationToken cancellationToken = default)
        {
            return RegisterSchemaAsync(subject, schema, cancellationToken);
        }

        public Task<IReadOnlyList<string>> GetAllSubjectsAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<string>>(_schemasBySubject.Keys.ToArray());
        }

        public Task<IReadOnlyList<int>> GetVersionsAsync(
            string subject,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<int>>([_schemasBySubject[subject].Version]);
        }

        public Task<bool> IsCompatibleAsync(
            string subject,
            Schema schema,
            string version = "latest",
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<int>> DeleteSubjectAsync(
            string subject,
            bool permanent = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_schemasBySubject.Remove(subject, out RegisteredSchema? registered))
            {
                return Task.FromResult<IReadOnlyList<int>>([]);
            }

            _schemasById.Remove(registered.Id);
            var guid = Guid.Parse(registered.Guid!);
            foreach ((Guid Guid, string? Format) key in _schemasByGuid.Keys.Where(key => key.Guid == guid).ToArray())
            {
                _schemasByGuid.Remove(key);
            }

            return Task.FromResult<IReadOnlyList<int>>([registered.Version]);
        }

        public bool TryGetCachedSchema(int id, out Schema schema)
        {
            if (_schemasById.TryGetValue(id, out Schema? cached))
            {
                schema = cached;
                return true;
            }

            schema = null!;
            return false;
        }

        public bool TryGetCachedSchema(Guid guid, string? format, out Schema schema)
        {
            if (_schemasByGuid.TryGetValue((guid, format), out Schema? cached))
            {
                schema = cached;
                return true;
            }

            schema = null!;
            return false;
        }

        public bool TryGetCachedSchema(int id, string subject, out Schema schema)
        {
            if (_schemasBySubject.TryGetValue(subject, out RegisteredSchema? registered)
                && registered.Id == id)
            {
                schema = registered.Schema;
                return true;
            }

            schema = null!;
            return false;
        }

        public void Dispose()
        {
        }

        private static Guid GuidFromId(int id)
        {
            return new(id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }
    }

    private sealed class AotAliCloudKmsClientFactory : IAliCloudKmsClientFactory, IAliCloudKmsClient
    {
        public IAliCloudKmsClient CreateClient(AliCloudKmsClientConfiguration configuration)
        {
            return this;
        }

        public ValueTask<byte[]> EncryptAsync(
            string keyId,
            ReadOnlyMemory<byte> plaintext,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Transform(plaintext.Span, cancellationToken));
        }

        public ValueTask<byte[]> DecryptAsync(
            ReadOnlyMemory<byte> ciphertext,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Transform(ciphertext.Span, cancellationToken));
        }

        private static byte[] Transform(ReadOnlySpan<byte> input, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] output = input.ToArray();
            for (int index = 0; index < output.Length; index++)
            {
                output[index] ^= 0xa5;
            }

            return output;
        }
    }
}

internal sealed record AotPayload(int Id, string Name);

internal sealed class AotAvroRecord : ISpecificRecord
{
    public static readonly AvroSchema _SCHEMA = AvroSchema.Parse("""
        {
          "type": "record",
          "name": "AotAvroRecord",
          "fields": [
            { "name": "id", "type": "int" },
            { "name": "name", "type": "string" }
          ]
        }
        """);

    public int Id
    {
        get; set;
    }
    public string Name
    {
        get; set;
    } = string.Empty;
    public AvroSchema Schema => _SCHEMA;

    public AotAvroRecord()
    {
    }

    public object Get(int fieldPos)
    {
        return fieldPos switch
        {
            0 => Id,
            1 => Name,
            _ => throw new ArgumentOutOfRangeException(nameof(fieldPos), fieldPos, "Invalid field position.")
        };
    }

    public void Put(int fieldPos, object fieldValue)
    {
        switch (fieldPos)
        {
            case 0:
                Id = (int)fieldValue;
                break;
            case 1:
                Name = fieldValue.ToString() ?? string.Empty;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fieldPos), fieldPos, "Invalid field position.");
        }
    }
}

[AvroRecord(Name = "AotAvroPoco", Namespace = "Dekaf.Tests.Aot")]
internal sealed partial class AotAvroPoco
{
    public int Id
    {
        get; init;
    }
    public required string Name
    {
        get; init;
    }

    [AvroField(Precision = 8, Scale = 2)]
    public decimal Amount
    {
        get; init;
    }
}

internal sealed class AotProtobufMessage : IMessage<AotProtobufMessage>, IBufferMessage
{
    private static readonly MessageParser<AotProtobufMessage> s_parserInstance = new(() => new AotProtobufMessage());
    private static readonly MessageDescriptor s_descriptorInstance;
    private UnknownFieldSet? _unknownFields;

    static AotProtobufMessage()
    {
        var fileDescriptorProto = new FileDescriptorProto
        {
            Name = "aot_message.proto",
            Package = "dekaf.tests.aot",
            Syntax = "proto3"
        };

        fileDescriptorProto.MessageType.Add(new DescriptorProto
        {
            Name = "AotProtobufMessage",
            Options = CreateValidationOptions(),
            Field =
            {
                new FieldDescriptorProto
                {
                    Name = "id",
                    Number = 1,
                    Type = FieldDescriptorProto.Types.Type.Int32,
                    Label = FieldDescriptorProto.Types.Label.Optional
                },
                new FieldDescriptorProto
                {
                    Name = "name",
                    Number = 2,
                    Type = FieldDescriptorProto.Types.Type.String,
                    Label = FieldDescriptorProto.Types.Label.Optional
                },
                new FieldDescriptorProto
                {
                    Name = "value",
                    Number = 3,
                    Type = FieldDescriptorProto.Types.Type.Double,
                    Label = FieldDescriptorProto.Types.Label.Optional
                }
            }
        });

        s_descriptorInstance = FileDescriptor.BuildFromByteStrings([fileDescriptorProto.ToByteString()])
            .Single()
            .MessageTypes[0];
    }

    private static MessageOptions CreateValidationOptions()
    {
        using var ruleStream = new MemoryStream();
        using (var ruleOutput = new CodedOutputStream(ruleStream, leaveOpen: true))
        {
            ruleOutput.WriteTag(1, WireFormat.WireType.LengthDelimited);
            ruleOutput.WriteString("positive-id");
            ruleOutput.WriteTag(3, WireFormat.WireType.LengthDelimited);
            ruleOutput.WriteString("this.id > 0");
        }

        using var metaStream = new MemoryStream();
        using (var metaOutput = new CodedOutputStream(metaStream, leaveOpen: true))
        {
            metaOutput.WriteTag(4, WireFormat.WireType.LengthDelimited);
            metaOutput.WriteBytes(ByteString.CopyFrom(ruleStream.ToArray()));
        }

        using var optionsStream = new MemoryStream();
        using (var optionsOutput = new CodedOutputStream(optionsStream, leaveOpen: true))
        {
            optionsOutput.WriteTag(1088, WireFormat.WireType.LengthDelimited);
            optionsOutput.WriteBytes(ByteString.CopyFrom(metaStream.ToArray()));
        }

        return MessageOptions.Parser.ParseFrom(optionsStream.ToArray());
    }

    public int Id
    {
        get; set;
    }
    public string Name
    {
        get; set;
    } = string.Empty;
    public double Value
    {
        get; set;
    }
    public static MessageParser<AotProtobufMessage> Parser => s_parserInstance;
    public static MessageDescriptor Descriptor => s_descriptorInstance;
    MessageDescriptor IMessage.Descriptor => s_descriptorInstance;

    public int CalculateSize()
    {
        int size = 0;
        if (Id != 0)
        {
            size += 1 + CodedOutputStream.ComputeInt32Size(Id);
        }

        if (!string.IsNullOrEmpty(Name))
        {
            size += 1 + CodedOutputStream.ComputeStringSize(Name);
        }

        if (Value != 0)
        {
            size += 1 + 8;
        }

        return size;
    }

    public AotProtobufMessage Clone()
    {
        return new()
        {
            Id = Id,
            Name = Name,
            Value = Value
        };
    }

    public bool Equals(AotProtobufMessage? other)
    {
        return other is not null && Id == other.Id && Name == other.Name && Value.Equals(other.Value);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as AotProtobufMessage);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Id, Name, Value);
    }

    public void MergeFrom(AotProtobufMessage message)
    {
        if (message.Id != 0)
        {
            Id = message.Id;
        }

        if (!string.IsNullOrEmpty(message.Name))
        {
            Name = message.Name;
        }

        if (message.Value != 0)
        {
            Value = message.Value;
        }
    }

    public void MergeFrom(CodedInputStream input)
    {
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 8:
                    Id = input.ReadInt32();
                    break;
                case 18:
                    Name = input.ReadString();
                    break;
                case 25:
                    Value = input.ReadDouble();
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }
    }

    public void WriteTo(CodedOutputStream output)
    {
        if (Id != 0)
        {
            output.WriteRawTag(8);
            output.WriteInt32(Id);
        }

        if (!string.IsNullOrEmpty(Name))
        {
            output.WriteRawTag(18);
            output.WriteString(Name);
        }

        if (Value != 0)
        {
            output.WriteRawTag(25);
            output.WriteDouble(Value);
        }
    }

    void IBufferMessage.InternalMergeFrom(ref ParseContext input)
    {
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 8:
                    Id = input.ReadInt32();
                    break;
                case 18:
                    Name = input.ReadString();
                    break;
                case 25:
                    Value = input.ReadDouble();
                    break;
                default:
                    _unknownFields = UnknownFieldSet.MergeFieldFrom(_unknownFields, ref input);
                    break;
            }
        }
    }

    void IBufferMessage.InternalWriteTo(ref WriteContext output)
    {
        if (Id != 0)
        {
            output.WriteRawTag(8);
            output.WriteInt32(Id);
        }

        if (!string.IsNullOrEmpty(Name))
        {
            output.WriteRawTag(18);
            output.WriteString(Name);
        }

        if (Value != 0)
        {
            output.WriteRawTag(25);
            output.WriteDouble(Value);
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AotPayload))]
internal sealed partial class AotJsonContext : JsonSerializerContext;
