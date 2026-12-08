using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Dekaf.Protocol.Records;
using Dekaf.SchemaRegistry;
using Dekaf.Security.Sasl;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.SchemaRegistry;

/// <summary>A Schema Registry request that fails because the client cannot get an OAuth token.</summary>
public sealed class SchemaRegistryTokenFailureTests
{
    [Test]
    [MatrixDataSource]
    public async Task RejectedOrUnreadableTokenResponse_NeedsOperator(
        [Matrix("rejected", "html", "array", "empty")] string response,
        [Matrix(true, false)] bool configuredProvider)
    {
        Exception failure = await GetFailureAsync(response, configuredProvider);

        await Assert.That(failure).IsTypeOf<AuthenticationException>();
        await AssertClassifiedAsync(failure, transient: false);
        if (response == "html")
        {
            await Assert.That(failure.InnerException).IsAssignableTo<JsonException>();
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task TemporaryTokenEndpointFailure_IsTransient(
        [Matrix("unavailable", "refused")] string response,
        [Matrix(true, false)] bool configuredProvider)
    {
        Exception failure = await GetFailureAsync(response, configuredProvider);

        await AssertClassifiedAsync(failure, transient: true);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ApplicationTokenProviderFailure_IsNotCausedByRecord(bool temporary, bool throwsSynchronously)
    {
        // An identity SDK has its own exception types, and may keep the network error as the cause.
        var sdkFailure = new FormatException("SDK failure", temporary ? new SocketException() : null);

        Exception failure = await GetFailureAsync(_ => throwsSynchronously
            ? throw sdkFailure
            : ValueTask.FromException<OAuthBearerToken>(sdkFailure));

        await Assert.That(failure).IsTypeOf<AuthenticationException>();
        await Assert.That(failure.InnerException).IsSameReferenceAs(sdkFailure);
        await AssertClassifiedAsync(failure, temporary);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ApplicationTokenProviderReturnsNull_IsNotCausedByRecord(bool completesSynchronously)
    {
        Exception failure = await GetFailureAsync(async _ =>
        {
            if (!completesSynchronously)
            {
                await Task.Yield();
            }

            return null!;
        });

        await Assert.That(failure).IsTypeOf<AuthenticationException>();
        await AssertClassifiedAsync(failure, transient: false);
    }

    [Test]
    public async Task CallerCancels_ProviderThrowsItsOwnType_ReportsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using SchemaRegistryClient client = CreateClient(async _ =>
        {
            await cancellation.CancelAsync();
            throw new FormatException("SDK call cancelled");
        });

        await Assert.That(async () => await client.GetSchemaAsync(1, cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task RequestTimesOut_ProviderThrowsItsOwnType_ReportsTimeout()
    {
        using SchemaRegistryClient client = CreateClient(
            async token =>
            {
                var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using CancellationTokenRegistration registration = token.Register(() => timedOut.SetResult());
                await timedOut.Task;
                throw new FormatException("SDK call cancelled");
            },
            requestTimeoutMs: 50);

        OperationCanceledException? failure = await Assert.That(async () => await client.GetSchemaAsync(1))
            .Throws<OperationCanceledException>();

        await Assert.That(failure!.InnerException).IsTypeOf<TimeoutException>();
        await Assert.That(ServiceRestartPolicy.CanRestartPollAfter(failure)).IsTrue();
    }

    /// <summary>What the client throws when the token endpoint gives <paramref name="response"/>.</summary>
    internal static async Task<Exception> GetFailureAsync(string response, bool configuredProvider = true)
    {
        var config = new OAuthBearerConfig
        {
            TokenEndpointUrl = "https://auth.local/token",
            ClientId = "client",
            ClientSecret = "secret"
        };
        using var httpClient = new HttpClient(new TokenEndpointHandler(response));
        using var provider = new OAuthBearerTokenProvider(config, httpClient);
        if (!configuredProvider)
        {
            return await GetFailureAsync(provider.GetTokenAsync);
        }

        using var client = new SchemaRegistryClient(
            new SchemaRegistryConfig { Url = "http://registry.local", OAuthBearerConfig = config },
            new UnreachableHandler(),
            oauthBearerTokenProviderFactory: _ => provider.GetTokenAsync);
        return await GetFailureAsync(client);
    }

    private static async Task<Exception> GetFailureAsync(Func<CancellationToken, ValueTask<OAuthBearerToken>> provider)
    {
        using SchemaRegistryClient client = CreateClient(provider);
        return await GetFailureAsync(client);
    }

    private static async Task<Exception> GetFailureAsync(SchemaRegistryClient client)
    {
        try
        {
            _ = await client.GetSchemaAsync(1);
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new InvalidOperationException("The schema lookup did not fail.");
    }

    private static SchemaRegistryClient CreateClient(
        Func<CancellationToken, ValueTask<OAuthBearerToken>> provider, int requestTimeoutMs = 30000)
    {
        return new SchemaRegistryClient(
            new SchemaRegistryConfig
            {
                Url = "http://registry.local",
                OAuthBearerTokenProvider = provider,
                RequestTimeoutMs = requestTimeoutMs
            },
            new UnreachableHandler());
    }

    private static async Task AssertClassifiedAsync(Exception cause, bool transient)
    {
        var failure = new RecordDeserializationException(
            DeserializationExceptionOrigin.Value,
            new TopicPartition("orders", 0),
            offset: 0,
            timestampMs: 0,
            TimestampType.CreateTime,
            keyData: null,
            valueData: null,
            headers: [],
            cause);

        await Assert.That(DeserializationFailure.IsCausedByRecord(failure)).IsFalse();
        await Assert.That(DeserializationFailure.IsTransient(failure)).IsEqualTo(transient);
    }

    private sealed class TokenEndpointHandler(string response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            (HttpStatusCode status, string body) = response switch
            {
                "rejected" => (HttpStatusCode.Unauthorized, """{"error":"invalid_client"}"""),
                "unavailable" => (HttpStatusCode.ServiceUnavailable, ""),
                "html" => (HttpStatusCode.OK, "<html>Sign in</html>"),
                "array" => (HttpStatusCode.OK, "[]"),
                "empty" => (HttpStatusCode.OK, "{}"),
                "refused" => throw new HttpRequestException(
                    HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused)),
                _ => throw new InvalidOperationException($"Unknown response {response}.")
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    /// <summary>No request may reach the registry without a token.</summary>
    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("The registry received a request.");
        }
    }
}
