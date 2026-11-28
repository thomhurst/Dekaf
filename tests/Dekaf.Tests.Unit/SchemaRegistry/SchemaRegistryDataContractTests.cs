using System.Net;
using System.Text.Json;
using Dekaf.SchemaRegistry;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaRegistryDataContractTests
{
    [Test]
    public async Task RegisterSchemaAsync_SendsMetadataAndRuleSet()
    {
        var handler = new CapturingSchemaRegistryHandler("""{ "id": 7 }""");
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local"
        }, handler);

        Schema schema = CreateDataContractSchema();

        int id = await client.RegisterSchemaAsync("orders-value", schema);

        await Assert.That(id).IsEqualTo(7);
        using var document = JsonDocument.Parse(handler.LastRequestBody!);
        JsonElement root = document.RootElement;
        JsonElement metadata = root.GetProperty("metadata");
        JsonElement rule = root.GetProperty("ruleSet").GetProperty("encodingRules")[0];

        await Assert.That(metadata.GetProperty("tags").GetProperty("$.name")[0].GetString()).IsEqualTo("PII");
        await Assert.That(metadata.GetProperty("properties").GetProperty("owner").GetString()).IsEqualTo("payments");
        await Assert.That(rule.GetProperty("kind").GetString()).IsEqualTo("TRANSFORM");
        await Assert.That(rule.GetProperty("mode").GetString()).IsEqualTo("WRITEREAD");
        await Assert.That(rule.GetProperty("params").GetProperty("encrypt.kek.name").GetString())
            .IsEqualTo("payments-kek");
    }

    [Test]
    public async Task GetSchemaBySubjectAsync_MapsMetadataAndRuleSet()
    {
        var handler = new CapturingSchemaRegistryHandler("""
            {
              "subject": "orders-value",
              "version": 3,
              "id": 42,
              "schema": "{\"type\":\"object\"}",
              "schemaType": "JSON",
              "metadata": {
                "tags": { "$.name": [ "PII" ] },
                "properties": { "owner": "payments" },
                "sensitive": [ "owner" ]
              },
              "ruleSet": {
                "encodingRules": [
                  {
                    "name": "encryptPii",
                    "doc": "Encrypt PII fields",
                    "kind": "TRANSFORM",
                    "mode": "WRITEREAD",
                    "type": "ENCRYPT",
                    "tags": [ "PII" ],
                    "params": { "encrypt.kek.name": "payments-kek" },
                    "expr": "message.name",
                    "onSuccess": "NONE",
                    "onFailure": "ERROR",
                    "disabled": false
                  }
                ]
              }
            }
            """);
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local"
        }, handler);

        RegisteredSchema registered = await client.GetSchemaBySubjectAsync("orders-value");
        SchemaMetadata metadata = registered.Schema.Metadata!;
        SchemaRuleSet ruleSet = registered.Schema.RuleSet!;
        SchemaRule rule = ruleSet.EncodingRules![0];

        await Assert.That(registered.Id).IsEqualTo(42);
        await Assert.That(metadata.Tags!["$.name"]).Contains("PII");
        await Assert.That(metadata.Properties!["owner"]).IsEqualTo("payments");
        await Assert.That(metadata.Sensitive!).Contains("owner");

        await Assert.That(rule.Name).IsEqualTo("encryptPii");
        await Assert.That(rule.Kind).IsEqualTo(SchemaRuleKind.Transform);
        await Assert.That(rule.Mode).IsEqualTo(SchemaRuleMode.WriteRead);
        await Assert.That(rule.Type).IsEqualTo("ENCRYPT");
        await Assert.That(rule.Tags!).Contains("PII");
        await Assert.That(rule.Parameters!["encrypt.kek.name"]).IsEqualTo("payments-kek");
        await Assert.That(rule.Expr).IsEqualTo("message.name");
    }

    [Test]
    public async Task GetSchemaBySubjectAsync_IncludesDeletedVersionWhenRequested()
    {
        var handler = new CapturingSchemaRegistryHandler("""
            {
              "subject": "orders-value",
              "version": 2,
              "id": 42,
              "schema": "{\"type\":\"object\"}",
              "schemaType": "JSON"
            }
            """);
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local"
        }, handler);

        await client.GetSchemaBySubjectAsync(
            "orders-value",
            "2",
            ignoreDeletedSchemas: false);

        await Assert.That(handler.LastRequestUri!.AbsolutePath)
            .IsEqualTo("/subjects/orders-value/versions/2");
        await Assert.That(handler.LastRequestUri!.Query).IsEqualTo("?deleted=true");
    }

    [Test]
    public async Task LookupSchemaAsync_PostsExactSchemaAndReturnsRegisteredVersion()
    {
        var handler = new CapturingSchemaRegistryHandler("""
            {
              "subject": "shared/common.proto",
              "version": 4,
              "id": 42,
              "schema": "canonical-descriptor-base64",
              "schemaType": "PROTOBUF"
            }
            """);
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local"
        }, handler);
        var schema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "request-descriptor-base64"
        };
        client.CacheSchema(42, subject: null, schema);

        RegisteredSchema registered = await client.LookupSchemaAsync(
            "shared/common.proto",
            schema,
            ignoreDeletedSchemas: true,
            normalize: true);

        await Assert.That(registered.Id).IsEqualTo(42);
        await Assert.That(registered.Version).IsEqualTo(4);
        await Assert.That(registered.Schema.SchemaString).IsEqualTo("canonical-descriptor-base64");
        await Assert.That(client.TryGetCachedSchema(42, out Schema cachedSchema)).IsTrue();
        await Assert.That(cachedSchema.SchemaString).IsEqualTo("canonical-descriptor-base64");
        await Assert.That(handler.LastRequestUri!.AbsolutePath)
            .IsEqualTo("/subjects/shared%2Fcommon.proto");
        await Assert.That(handler.LastRequestUri.Query).IsEqualTo("?normalize=true&deleted=false");
        using var document = JsonDocument.Parse(handler.LastRequestBody!);
        await Assert.That(document.RootElement.GetProperty("schema").GetString())
            .IsEqualTo("request-descriptor-base64");
        await Assert.That(document.RootElement.GetProperty("schemaType").GetString())
            .IsEqualTo("PROTOBUF");
    }

    [Test]
    public async Task LookupSchemaAsync_IncludesDeletedSchemasWithoutCachingActiveRegistration()
    {
        var handler = new CapturingSchemaRegistryHandler("""
            {
              "subject": "shared/common.proto",
              "version": 4,
              "id": 42,
              "schema": "descriptor-base64",
              "schemaType": "PROTOBUF"
            }
            """);
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local"
        }, handler);
        var schema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = "descriptor-base64"
        };

        await client.LookupSchemaAsync("shared/common.proto", schema, ignoreDeletedSchemas: false);

        await Assert.That(handler.LastRequestUri!.Query).IsEqualTo("?normalize=false&deleted=true");

        await client.GetOrRegisterSchemaAsync("shared/common.proto", schema);

        await Assert.That(handler.RequestCount).IsEqualTo(2);
    }

    private static Schema CreateDataContractSchema()
    {
        return new()
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "object" }""",
            Metadata = new SchemaMetadata
            {
                Tags = new Dictionary<string, IReadOnlySet<string>>
                {
                    ["$.name"] = new HashSet<string>(StringComparer.Ordinal) { "PII" }
                },
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["owner"] = "payments"
                },
                Sensitive = new HashSet<string>(StringComparer.Ordinal) { "owner" }
            },
            RuleSet = new SchemaRuleSet
            {
                EncodingRules =
                [
                    new SchemaRule
                    {
                        Name = "encryptPii",
                        Doc = "Encrypt PII fields",
                        Kind = SchemaRuleKind.Transform,
                        Mode = SchemaRuleMode.WriteRead,
                        Type = "ENCRYPT",
                        Tags = new HashSet<string>(StringComparer.Ordinal) { "PII" },
                        Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["encrypt.kek.name"] = "payments-kek"
                        }
                    }
                ]
            }
        };
    }

    private sealed class CapturingSchemaRegistryHandler(string responseContent) : HttpMessageHandler
    {
        public string? LastRequestBody
        {
            get; private set;
        }
        public Uri? LastRequestUri
        {
            get; private set;
        }
        public int RequestCount
        {
            get; private set;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            LastRequestUri = request.RequestUri;
            if (request.Content is not null)
            {
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseContent)
            };
        }
    }
}
