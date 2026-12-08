using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Dekaf.SchemaRegistry;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaRegistryRetryTests
{
    internal const HttpStatusCode ConnectionError = 0;

    private const string SuccessJson =
        """{"subject":"orders-value","version":1,"id":7,"schemaType":"JSON","schema":"{\"type\":\"integer\"}"}""";

    [Test]
    [Arguments(HttpStatusCode.RequestTimeout)]
    [Arguments(HttpStatusCode.TooManyRequests)]
    [Arguments(HttpStatusCode.InternalServerError)]
    [Arguments(HttpStatusCode.ServiceUnavailable)]
    [Arguments(ConnectionError)]
    public async Task PrepareAsync_FirstRequestFailsTemporarily_Recovers(HttpStatusCode firstResponse)
    {
        var time = new ManualTimeProvider();
        var handler = new ScriptedHandler(firstResponse, HttpStatusCode.OK);
        using SchemaRegistryClient client = NewClient(NewConfig(), handler, time);
        await using var serializer = new SchemaRegistrySerializer<int>(
            client,
            static (_, _) =>
            {
            },
            static _ => NewSchema());

        Task<ResolvedSchemaContext> preparation = serializer.PrepareAsync("orders", 42).AsTask();
        _ = await time.WaitForNextTimerAsync();
        await Assert.That(handler.Hosts).Count().IsEqualTo(1);

        time.Advance(TimeSpan.FromSeconds(2));
        ResolvedSchemaContext resolved = await preparation;

        await Assert.That(resolved.SchemaId).IsEqualTo(7);
        await Assert.That(handler.Hosts).Count().IsEqualTo(2);
    }

    [Test]
    public async Task EveryAttemptFails_StopsAtLimitWithGrowingWaits()
    {
        var time = new ManualTimeProvider();
        var handler = new ScriptedHandler(HttpStatusCode.ServiceUnavailable);
        using SchemaRegistryClient client = NewClient(
            new SchemaRegistryConfig
            {
                Url = "http://primary",
                MaxRetries = 4,
                RetryBackoffMs = 1000,
                RetryBackoffMaxMs = 4000
            },
            handler,
            time);

        Task<Schema> request = client.GetSchemaAsync(7);
        double[] expectedWaits = [1000, 2000, 4000, 4000];
        foreach (double expectedWait in expectedWaits)
        {
            TimeSpan wait = await time.WaitForNextTimerAsync();
            await Assert.That(wait.TotalMilliseconds)
                .IsBetween(expectedWait * 0.8, Math.Min(4000, expectedWait * 1.2));
            time.Advance(wait);
        }

        SchemaRegistryException? exception = await Assert.ThrowsAsync<SchemaRegistryException>(() => request);

        await Assert.That(exception!.ErrorCode).IsEqualTo(503);
        await Assert.That(handler.Hosts).Count().IsEqualTo(5);
    }

    [Test]
    public async Task Defaults_RetryThreeTimesAndKeepConnectionExceptionType()
    {
        var time = new ManualTimeProvider();
        var handler = new ScriptedHandler(ConnectionError);
        using SchemaRegistryClient client = NewClient(NewConfig(), handler, time);

        Task<Schema> request = client.GetSchemaAsync(7);
        for (int retry = 0; retry < 3; retry++)
        {
            time.Advance(await time.WaitForNextTimerAsync());
        }

        await Assert.That(() => request).Throws<HttpRequestException>();
        await Assert.That(handler.Hosts).Count().IsEqualTo(4);
    }

    [Test]
    public async Task ZeroRetries_ReturnsFirstFailure()
    {
        var handler = new ScriptedHandler(HttpStatusCode.ServiceUnavailable);
        using SchemaRegistryClient client = NewClient(
            new SchemaRegistryConfig { Url = "http://primary", MaxRetries = 0 },
            handler,
            new ManualTimeProvider());

        await Assert.That(() => client.GetSchemaAsync(7)).Throws<SchemaRegistryException>();
        await Assert.That(handler.Hosts).Count().IsEqualTo(1);
    }

    [Test]
    public async Task SeveralUrls_FailOverAtOnceAndWaitOnlyAfterAllFailed()
    {
        var time = new ManualTimeProvider();
        var handler = new ScriptedHandler(
            HttpStatusCode.ServiceUnavailable,
            ConnectionError,
            HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.OK);
        using SchemaRegistryClient client = NewClient(
            new SchemaRegistryConfig { Url = "http://primary,http://secondary" },
            handler,
            time);

        Task<int> registration = client.RegisterSchemaAsync("orders-value", NewSchema());
        TimeSpan wait = await time.WaitForNextTimerAsync();
        await Assert.That(handler.Hosts).IsEquivalentTo(["primary", "secondary"]);

        time.Advance(wait);

        // The second round succeeds on its second URL without another wait.
        await Assert.That(await registration).IsEqualTo(7);
        string[] expectedHosts = ["primary", "secondary", "primary", "secondary"];
        await Assert.That(handler.Hosts.SequenceEqual(expectedHosts)).IsTrue();
    }

    [Test]
    [Arguments(HttpStatusCode.Unauthorized)]
    [Arguments(HttpStatusCode.NotFound)]
    [Arguments(HttpStatusCode.Conflict)]
    [Arguments(HttpStatusCode.UnprocessableEntity)]
    public async Task PermanentError_IsReturnedAtOnce(HttpStatusCode statusCode)
    {
        var handler = new ScriptedHandler(statusCode);
        using SchemaRegistryClient client = NewClient(NewConfig(), handler, new ManualTimeProvider());

        SchemaRegistryException? exception =
            await Assert.ThrowsAsync<SchemaRegistryException>(() => client.GetSchemaAsync(7));

        await Assert.That(exception!.ErrorCode).IsEqualTo((int)statusCode);
        await Assert.That(handler.Hosts).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Cancellation_EndsWait()
    {
        var time = new ManualTimeProvider();
        var handler = new ScriptedHandler(HttpStatusCode.ServiceUnavailable);
        using SchemaRegistryClient client = NewClient(NewConfig(), handler, time);
        using var cancellation = new CancellationTokenSource();

        Task<Schema> request = client.GetSchemaAsync(7, cancellation.Token);
        _ = await time.WaitForNextTimerAsync();
        await cancellation.CancelAsync();

        // The clock never advances, so only the cancellation can end the wait.
        OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(
            () => request.WaitAsync(TimeSpan.FromSeconds(30)));

        await Assert.That(exception!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(handler.Hosts).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Dispose_EndsWaitWithLastFailure()
    {
        var time = new ManualTimeProvider();
        var handler = new ScriptedHandler(HttpStatusCode.ServiceUnavailable);
        SchemaRegistryClient client = NewClient(NewConfig(), handler, time);

        Task<Schema> request = client.GetSchemaAsync(7);
        _ = await time.WaitForNextTimerAsync();
        client.Dispose();

        SchemaRegistryException? exception = await Assert.ThrowsAsync<SchemaRegistryException>(
            () => request.WaitAsync(TimeSpan.FromSeconds(30)));

        await Assert.That(exception!.ErrorCode).IsEqualTo(503);
        await Assert.That(handler.Hosts).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments(-1, 1000, 20000)]
    [Arguments(3, -1, 20000)]
    [Arguments(3, 1000, 999)]
    [Arguments(3, 0, -1)]
    public async Task InvalidOptions_AreRejected(int maxRetries, int retryBackoffMs, int retryBackoffMaxMs)
    {
        var config = new SchemaRegistryConfig
        {
            Url = "http://primary",
            MaxRetries = maxRetries,
            RetryBackoffMs = retryBackoffMs,
            RetryBackoffMaxMs = retryBackoffMaxMs
        };

        await Assert.That(() => new SchemaRegistryClient(config)).Throws<ArgumentOutOfRangeException>();
    }

    private static SchemaRegistryConfig NewConfig()
    {
        return new SchemaRegistryConfig { Url = "http://primary" };
    }

    private static Schema NewSchema()
    {
        return new Schema { SchemaType = SchemaType.Json, SchemaString = """{"type":"integer"}""" };
    }

    private static SchemaRegistryClient NewClient(
        SchemaRegistryConfig config,
        HttpMessageHandler handler,
        TimeProvider timeProvider)
    {
        return new SchemaRegistryClient(config, handler, oauthBearerTokenProviderFactory: null, timeProvider);
    }

    /// <summary>Answers requests in order and repeats the last answer.</summary>
    private sealed class ScriptedHandler(params HttpStatusCode[] responses) : HttpMessageHandler
    {
        private int _requestCount;

        public ConcurrentQueue<string> Hosts
        {
            get;
        } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Hosts.Enqueue(request.RequestUri!.Host);
            int index = Math.Min(Interlocked.Increment(ref _requestCount), responses.Length) - 1;
            HttpStatusCode statusCode = responses[index];
            if (statusCode == ConnectionError)
            {
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"));
            }

            string content = statusCode == HttpStatusCode.OK ? SuccessJson : "unavailable";
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
        }
    }
}
