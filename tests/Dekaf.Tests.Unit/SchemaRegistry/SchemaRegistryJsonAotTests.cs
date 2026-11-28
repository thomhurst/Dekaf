using System.Buffers;
using System.Buffers.Binary;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaRegistryJsonAotTests
{
    private const string JsonSchema = """
        {
          "type": "object",
          "properties": {
            "id": { "type": "integer" },
            "name": { "type": "string" }
          }
        }
        """;

    [Test]
    public async Task SchemaRegistryJsonContext_SerializesAndDeserializesRegistryDtos()
    {
        var request = new RegisterSchemaRequest
        {
            Schema = JsonSchema,
            SchemaType = "JSON",
            References =
            [
                new SchemaReferenceDto
                {
                    Name = "shared",
                    Subject = "shared-value",
                    Version = 2
                }
            ],
            Metadata = new SchemaMetadataDto
            {
                Tags = new Dictionary<string, HashSet<string>>
                {
                    ["$.name"] = ["PII"]
                },
                Properties = new Dictionary<string, string>
                {
                    ["owner"] = "payments"
                },
                Sensitive = ["owner"]
            },
            RuleSet = new SchemaRuleSetDto
            {
                EncodingRules =
                [
                    new SchemaRuleDto
                    {
                        Name = "encryptPii",
                        Kind = "TRANSFORM",
                        Mode = "WRITEREAD",
                        Type = "ENCRYPT",
                        Tags = ["PII"],
                        Params = new Dictionary<string, string>
                        {
                            ["encrypt.kek.name"] = "payments-kek"
                        }
                    }
                ]
            }
        };

        byte[] requestJson = JsonSerializer.SerializeToUtf8Bytes(
            request,
            SchemaRegistryJsonContext.Default.RegisterSchemaRequest);
        RegisterSchemaRequest? roundTrippedRequest = JsonSerializer.Deserialize(
            requestJson,
            SchemaRegistryJsonContext.Default.RegisterSchemaRequest);

        ReadOnlySpan<byte> subjectResponseJson = """
            {
              "subject": "orders-value",
              "version": 3,
              "id": 42,
              "guid": "01234567-89ab-cdef-0123-456789abcdef",
              "schema": "{}",
              "schemaType": "JSON",
              "references": [
                {
                  "name": "shared",
                  "subject": "shared-value",
                  "version": 2
                }
              ],
              "metadata": {
                "tags": { "$.name": [ "PII" ] },
                "properties": { "owner": "payments" },
                "sensitive": [ "owner" ]
              },
              "ruleSet": {
                "encodingRules": [
                  {
                    "name": "encryptPii",
                    "kind": "TRANSFORM",
                    "mode": "WRITEREAD",
                    "type": "ENCRYPT",
                    "tags": [ "PII" ],
                    "params": { "encrypt.kek.name": "payments-kek" }
                  }
                ]
              }
            }
            """u8;
        GetSubjectVersionResponse? subjectResponse = JsonSerializer.Deserialize(
            subjectResponseJson,
            SchemaRegistryJsonContext.Default.GetSubjectVersionResponse);

        byte[] compatibilityJson = JsonSerializer.SerializeToUtf8Bytes(
            new CompatibilityResponse { IsCompatible = true },
            SchemaRegistryJsonContext.Default.CompatibilityResponse);
        byte[] updateCompatibilityJson = JsonSerializer.SerializeToUtf8Bytes(
            new UpdateCompatibilityRequest { Compatibility = "FULL_TRANSITIVE" },
            SchemaRegistryJsonContext.Default.UpdateCompatibilityRequest);
        GetCompatibilityResponse? getCompatibility = JsonSerializer.Deserialize(
            """{ "compatibilityLevel": "BACKWARD" }""",
            SchemaRegistryJsonContext.Default.GetCompatibilityResponse);
        UpdateCompatibilityResponse? updateCompatibility = JsonSerializer.Deserialize(
            """{ "compatibility": "FORWARD" }""",
            SchemaRegistryJsonContext.Default.UpdateCompatibilityResponse);
        byte[] associationJson = JsonSerializer.SerializeToUtf8Bytes(
            new AssociationCreateOrUpdateRequestDto
            {
                ResourceName = "orders",
                ResourceNamespace = "lkc-123",
                ResourceId = "lkc-123:orders",
                ResourceType = "topic",
                Associations =
                [
                    new AssociationCreateOrUpdateInfoDto
                    {
                        Subject = "orders-value",
                        AssociationType = "value",
                        Lifecycle = "STRONG"
                    }
                ]
            },
            SchemaRegistryJsonContext.Default.AssociationCreateOrUpdateRequestDto);
        AssociationResponseDto? associationResponse = JsonSerializer.Deserialize(
            """
            {
              "resourceName": "orders",
              "resourceNamespace": "lkc-123",
              "resourceId": "lkc-123:orders",
              "resourceType": "topic",
              "associations": []
            }
            """,
            SchemaRegistryJsonContext.Default.AssociationResponseDto);
        byte[] errorJson = JsonSerializer.SerializeToUtf8Bytes(
            new ErrorResponse { ErrorCode = 40401, Message = "missing" },
            SchemaRegistryJsonContext.Default.ErrorResponse);
        using var compatibilityDocument = JsonDocument.Parse(compatibilityJson);
        using var updateCompatibilityDocument = JsonDocument.Parse(updateCompatibilityJson);
        using var errorDocument = JsonDocument.Parse(errorJson);

        await Assert.That(roundTrippedRequest!.SchemaType).IsEqualTo("JSON");
        await Assert.That(roundTrippedRequest.References!.Count).IsEqualTo(1);
        await Assert.That(roundTrippedRequest.Metadata!.Tags!["$.name"]).Contains("PII");
        await Assert.That(roundTrippedRequest.RuleSet!.EncodingRules![0].Params!["encrypt.kek.name"]).IsEqualTo("payments-kek");
        await Assert.That(subjectResponse!.Subject).IsEqualTo("orders-value");
        await Assert.That(subjectResponse.Guid).IsEqualTo("01234567-89ab-cdef-0123-456789abcdef");
        await Assert.That(subjectResponse.References!.Count).IsEqualTo(1);
        await Assert.That(subjectResponse.Metadata!.Properties!["owner"]).IsEqualTo("payments");
        await Assert.That(subjectResponse.RuleSet!.EncodingRules![0].Mode).IsEqualTo("WRITEREAD");
        await Assert.That(compatibilityDocument.RootElement.TryGetProperty("is_compatible", out _)).IsTrue();
        await Assert.That(updateCompatibilityDocument.RootElement.GetProperty("compatibility").GetString())
            .IsEqualTo("FULL_TRANSITIVE");
        await Assert.That(getCompatibility!.CompatibilityLevel).IsEqualTo("BACKWARD");
        await Assert.That(updateCompatibility!.Compatibility).IsEqualTo("FORWARD");
        using var associationDocument = JsonDocument.Parse(associationJson);
        await Assert.That(associationDocument.RootElement.GetProperty("associations")[0]
            .GetProperty("subject").GetString()).IsEqualTo("orders-value");
        await Assert.That(associationResponse!.ResourceId).IsEqualTo("lkc-123:orders");
        await Assert.That(errorDocument.RootElement.TryGetProperty("error_code", out _)).IsTrue();
    }

    [Test]
    public async Task JsonSchemaRegistrySerializer_RoundTripsWithJsonTypeInfo()
    {
        var registry = new MockSchemaRegistryClient();
        await using var serializer = new JsonSchemaRegistrySerializer<SchemaRegistryAotPayload>(
            registry,
            JsonSchema,
            SchemaRegistryAotJsonContext.Default.SchemaRegistryAotPayload);
        await using var deserializer = new JsonSchemaRegistryDeserializer<SchemaRegistryAotPayload>(
            registry,
            SchemaRegistryAotJsonContext.Default.SchemaRegistryAotPayload);
        var payload = new SchemaRegistryAotPayload(7, "test");
        var context = new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
        var buffer = new ArrayBufferWriter<byte>();

        serializer.Serialize(payload, ref buffer, context);
        SchemaRegistryAotPayload result = deserializer.Deserialize(buffer.WrittenMemory, context);

        int schemaId = BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4));
        await Assert.That(buffer.WrittenSpan[0]).IsEqualTo((byte)0);
        await Assert.That(schemaId).IsGreaterThan(0);
        await Assert.That(result).IsEqualTo(payload);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1869:Cache and reuse 'JsonSerializerOptions' instances", Justification = "Each configuration is reused across alternating serializer calls.")]
    public async Task Serialize_AlternatingWriterOptions_MatchesSystemTextJson(bool useTypeInfo, bool prepared)
    {
        var registry = new MockSchemaRegistryClient();
        var compactOptions = new JsonSerializerOptions();
        var indentedOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        indentedOptions.IndentCharacter = '\t';
        indentedOptions.IndentSize = 1;
        indentedOptions.NewLine = "\n";
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<SchemaRegistryAotPayload> compactTypeInfo = new SchemaRegistryAotJsonContext(compactOptions).SchemaRegistryAotPayload;
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<SchemaRegistryAotPayload> indentedTypeInfo = new SchemaRegistryAotJsonContext(indentedOptions).SchemaRegistryAotPayload;
        await using JsonSchemaRegistrySerializer<SchemaRegistryAotPayload> compact = useTypeInfo
            ? new JsonSchemaRegistrySerializer<SchemaRegistryAotPayload>(registry, JsonSchema, compactTypeInfo)
            : new JsonSchemaRegistrySerializer<SchemaRegistryAotPayload>(registry, JsonSchema, compactOptions);
        await using JsonSchemaRegistrySerializer<SchemaRegistryAotPayload> indented = useTypeInfo
            ? new JsonSchemaRegistrySerializer<SchemaRegistryAotPayload>(registry, JsonSchema, indentedTypeInfo)
            : new JsonSchemaRegistrySerializer<SchemaRegistryAotPayload>(registry, JsonSchema, indentedOptions);
        var payload = new SchemaRegistryAotPayload(7, "<test> é");
        var context = new SerializationContext { Topic = "options", Component = SerializationComponent.Value };
        var compactPrepared = (IAsyncSerializerPreparationAdmission<SchemaRegistryAotPayload>)compact;
        var indentedPrepared = (IAsyncSerializerPreparationAdmission<SchemaRegistryAotPayload>)indented;
        SerializerPreparationAdmission compactAdmission = await compactPrepared.PrepareForSerializationAsync(payload, context);
        SerializerPreparationAdmission indentedAdmission = await indentedPrepared.PrepareForSerializationAsync(payload, context);
        string[] expected = new[]
        {
            useTypeInfo ? JsonSerializer.Serialize(payload, compactTypeInfo) : JsonSerializer.Serialize(payload, compactOptions),
            useTypeInfo ? JsonSerializer.Serialize(payload, indentedTypeInfo) : JsonSerializer.Serialize(payload, indentedOptions)
        };
        string[] actual = new string[6];
        int[] schemaIds = new int[6];
        var buffer = new ArrayBufferWriter<byte>();

        void SerializeNext(int index)
        {
            buffer.ResetWrittenCount();
            if (prepared)
            {
                if (index % 2 == 0)
                {
                    compactPrepared.SerializePrepared(payload, ref buffer, context, in compactAdmission);
                }
                else
                {
                    indentedPrepared.SerializePrepared(payload, ref buffer, context, in indentedAdmission);
                }
            }
            else
            {
                (index % 2 == 0 ? compact : indented).Serialize(payload, ref buffer, context);
            }
        }

        // No awaits while alternating the shared thread-static writer.
        for (int i = 0; i < actual.Length; i++)
        {
            SerializeNext(i);
            schemaIds[i] = BinaryPrimitives.ReadInt32BigEndian(buffer.WrittenSpan.Slice(1, 4));
            actual[i] = System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan[5..]);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            SerializeNext(i);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
        for (int i = 0; i < actual.Length; i++)
        {
            await Assert.That(actual[i]).IsEqualTo(expected[i % 2]);
            await Assert.That(schemaIds[i]).IsEqualTo(compactAdmission.SchemaId);
        }
    }
}

internal sealed record SchemaRegistryAotPayload(int Id, string Name);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SchemaRegistryAotPayload))]
internal sealed partial class SchemaRegistryAotJsonContext : JsonSerializerContext;
