using System.Net;
using System.Text;
using Avro.Generic;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaRegistryErrorDiagnosticsTests
{
    [Test]
    public async Task HtmlErrorPage_MessageQuotesBodyAndKeepsStatus()
    {
        const string Body = "<html><body><h1>502 Bad Gateway</h1></body></html>";
        using SchemaRegistryClient client = NewClient(HttpStatusCode.BadGateway, Body, "text/html");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That(exception.ErrorCode).IsEqualTo(502);
        await Assert.That(exception.Message).Contains("status 502 (BadGateway)");
        await Assert.That(exception.Message).Contains($"Response body: {Body}");
    }

    [Test]
    public async Task PlainTextBody_MessageQuotesTrimmedBody()
    {
        using SchemaRegistryClient client = NewClient(HttpStatusCode.Forbidden, "  Request blocked by WAF\n", "text/plain");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(exception.Message).EndsWith("Response body: Request blocked by WAF");
    }

    [Test]
    public async Task LongBody_MessageQuotesBoundedPrefix()
    {
        string body = new string('a', 600) + new string('b', 20_000);
        using SchemaRegistryClient client = NewClient(HttpStatusCode.Forbidden, body, "text/plain");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.Message).Contains("first 512 characters");
        await Assert.That(exception.Message).EndsWith(new string('a', 512) + "...");
        await Assert.That(exception.Message).DoesNotContain("ab");
    }

    [Test]
    public async Task EmptyBody_MessageNamesStatusOnly()
    {
        using SchemaRegistryClient client = NewClient(HttpStatusCode.Unauthorized, "", "text/plain");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.Message).IsEqualTo("Schema Registry request failed with status 401 (Unauthorized)");
        await Assert.That(exception.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task RegistryError_KeepsRegistryCodeAndExposesHttpStatus()
    {
        using SchemaRegistryClient client = NewClient(
            HttpStatusCode.NotFound,
            """{"error_code":40403,"message":"Schema 7 not found"}""",
            "application/json");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.ErrorCode).IsEqualTo(40403);
        await Assert.That(exception.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(exception.Message).IsEqualTo("Schema 7 not found");
    }

    [Test]
    public async Task RegistryErrorWithByteOrderMark_KeepsRegistryCode()
    {
        using SchemaRegistryClient client = NewClient(
            HttpStatusCode.NotFound,
            "\uFEFF{\"error_code\":40403,\"message\":\"Schema 7 not found\"}",
            "application/json");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.ErrorCode).IsEqualTo(40403);
        await Assert.That(exception.Message).IsEqualTo("Schema 7 not found");
    }

    [Test]
    public async Task IsCompatibleAsync_MissingSubjectWithByteOrderMark_ReturnsTrue()
    {
        using SchemaRegistryClient client = NewClient(
            HttpStatusCode.NotFound,
            "\uFEFF{\"error_code\":40401,\"message\":\"Subject not found\"}",
            "application/json");

        bool compatible = await client.IsCompatibleAsync("orders-value", new Schema { SchemaString = "{}" });

        await Assert.That(compatible).IsTrue();
    }

    [Test]
    [Arguments("not json", "invalid compatibility response")]
    [Arguments("null", "null compatibility response")]
    public async Task IsCompatibleAsync_UnreadableResponse_ExposesHttpStatus(string body, string expected)
    {
        using SchemaRegistryClient client = NewClient(HttpStatusCode.OK, body, "application/json");

        SchemaRegistryException? exception = await Assert.ThrowsAsync<SchemaRegistryException>(() =>
            client.IsCompatibleAsync("orders-value", new Schema { SchemaString = "{}" }));

        await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(exception.Message).Contains(expected);
    }

    [Test]
    public async Task GetCompatibilityAsync_UnknownLevel_ExposesHttpStatus()
    {
        using SchemaRegistryClient client = NewClient(
            HttpStatusCode.OK, """{"compatibilityLevel":"SIDEWAYS"}""", "application/json");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetCompatibilityAsync());

        await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(exception.Message).Contains("unknown compatibility level 'SIDEWAYS'");
    }

    [Test]
    public async Task InvalidSchemaGuid_ExposesHttpStatus()
    {
        using SchemaRegistryClient client = NewClient(
            HttpStatusCode.OK, """{"id":42,"guid":"not-a-guid"}""", "application/json");

        SchemaRegistryException? exception = await Assert.ThrowsAsync<SchemaRegistryException>(() =>
            client.RegisterSchemaAsync("orders-value", new Schema { SchemaString = "{}" }));

        await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(exception.Message).Contains("invalid schema GUID");
    }

    [Test]
    public async Task JsonWithoutRegistryMessage_MessageQuotesBody()
    {
        const string Body = """{"error":"upstream unavailable"}""";
        using SchemaRegistryClient client = NewClient(HttpStatusCode.NotFound, Body, "application/json");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.ErrorCode).IsEqualTo(404);
        await Assert.That(exception.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(exception.Message).Contains($"Response body: {Body}");
    }

    [Test]
    public async Task EmptySuccessfulResponse_ExposesHttpStatus()
    {
        using SchemaRegistryClient client = NewClient(HttpStatusCode.OK, "null", "application/json");

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(exception.Message).Contains("empty schema response");
    }

    [Test]
    public async Task ConstructedException_HasNoHttpStatus()
    {
        var exception = new SchemaRegistryException(0, "No registry could be reached.");

        await Assert.That(exception.StatusCode).IsNull();
    }

    [Test]
    [Arguments("{\"id\":1}", "0x7B", "'{'", "unframed JSON")]
    [Arguments("[1,2,3]", "0x5B", "'['", "unframed JSON")]
    [Arguments("hello world", "0x68", "'h'", "unframed text")]
    public async Task UnframedPayload_DescribesFramingAndLikelyCause(
        string payload, string hexByte, string quotedByte, string cause)
    {
        string message = SchemaIdentityFraming.DescribeUnknownMagicByte(Encoding.UTF8.GetBytes(payload));

        await Assert.That(message).Contains($"Unknown magic byte {hexByte}");
        await Assert.That(message).Contains("magic byte 0x00 followed by a 4-byte big-endian schema ID");
        await Assert.That(message).Contains($"starts with {quotedByte}");
        await Assert.That(message).Contains(cause);
        await Assert.That(message).Contains("not written by a Schema Registry serializer");
    }

    [Test]
    public async Task BinaryPayload_DescribesFramingWithoutGuessingCause()
    {
        string message = SchemaIdentityFraming.DescribeUnknownMagicByte([0x02, 0, 0, 0, 1, 0]);

        await Assert.That(message).IsEqualTo(
            "Unknown magic byte 0x02. Schema Registry framing starts with magic byte 0x00 " +
            "followed by a 4-byte big-endian schema ID.");
    }

    [Test]
    public async Task SchemaRegistryDeserializer_UnframedJson_ExplainsCause()
    {
        using var client = new MockSchemaRegistryClient();
        await using var deserializer = new SchemaRegistryDeserializer<int>(client, static (_, _) => 0);

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.FromResult(deserializer.Deserialize(Encoding.UTF8.GetBytes("{\"id\":1}"), NewContext())));

        await Assert.That(exception!.Message).Contains("unframed JSON");
    }

    [Test]
    public async Task AvroDeserializer_UnframedJson_ExplainsCause()
    {
        using var client = new MockSchemaRegistryClient();
        await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(client);

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.FromResult(deserializer.Deserialize(Encoding.UTF8.GetBytes("{\"id\":1}"), NewContext())));

        await Assert.That(exception!.Message).Contains("unframed JSON");
    }

    private static SerializationContext NewContext()
    {
        return new SerializationContext
        {
            Topic = "orders",
            Component = SerializationComponent.Value
        };
    }

    private static SchemaRegistryClient NewClient(HttpStatusCode status, string body, string mediaType)
    {
        return new SchemaRegistryClient(
            new SchemaRegistryConfig
            {
                Url = "http://registry",
                MaxRetries = 0
            },
            new FixedResponseHandler(status, body, mediaType));
    }

    private sealed class FixedResponseHandler(HttpStatusCode status, string body, string mediaType)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType),
                RequestMessage = request
            });
        }
    }
}
