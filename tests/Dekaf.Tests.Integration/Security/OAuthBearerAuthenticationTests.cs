using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Integration.Security;

/// <summary>
/// Integration tests for the SASL/OAUTHBEARER authentication mechanism.
/// Verifies that producers, consumers, and admin clients can authenticate with a bearer
/// token, that messages round-trip over the authenticated connection, and that invalid
/// tokens are rejected by the broker with an <see cref="AuthenticationException"/>.
///
/// Uses a dedicated OAUTHBEARER-enabled Kafka container shared across the test session.
/// Tests use unique topics and consumer groups, so they run in parallel.
/// </summary>
[Category("Authentication")]
[ClassDataSource<OAuthBearerKafkaContainer>(Shared = SharedType.PerTestSession)]
public class OAuthBearerAuthenticationTests(OAuthBearerKafkaContainer oauthKafka)
{
    [Test]
    public async Task Producer_WithOAuthBearer_SuccessfullyProduces()
    {
        string topic = await oauthKafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithClientId("oauth-producer")
            .WithOAuthBearer(OAuthBearerKafkaContainer.GetTokenAsync)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "oauth-key",
            Value = "oauth-value"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithOAuthBearerJwtBearer_SuccessfullyProduces()
    {
        string topic = await oauthKafka.CreateTestTopicAsync();
        using var rsa = RSA.Create(2048);
        await using var tokenEndpoint = JwtBearerTokenEndpoint.Start(
            OAuthBearerKafkaContainer.CreateToken(OAuthBearerKafkaContainer.Principal));

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithClientId("oauth-jwt-bearer-producer")
            .WithOAuthBearerJwtBearer(options =>
            {
                options.TokenEndpoint = tokenEndpoint.Url;
                options.ClientId = OAuthBearerKafkaContainer.Principal;
                options.PrivateKey = rsa;
                options.Audience = tokenEndpoint.Url;
                options.Scopes = ["kafka"];
            })
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "oauth-jwt-key",
            Value = "oauth-jwt-value"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(tokenEndpoint.RequestCount).IsEqualTo(1);
        await Assert.That(tokenEndpoint.LastForm["grant_type"]).IsEqualTo("urn:ietf:params:oauth:grant-type:jwt-bearer");
        await Assert.That(tokenEndpoint.LastForm["assertion"].Split('.').Length).IsEqualTo(3);
    }

    [Test]
    public async Task Consumer_WithOAuthBearer_SuccessfullyConsumes()
    {
        string topic = await oauthKafka.CreateTestTopicAsync();
        string groupId = $"oauth-consumer-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithClientId("oauth-producer-for-consumer")
            .WithOAuthBearer(OAuthBearerKafkaContainer.GetTokenAsync)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "oauth-consumer-key",
            Value = "oauth-consumer-value"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithClientId("oauth-consumer")
            .WithGroupId(groupId)
            .WithOAuthBearer(OAuthBearerKafkaContainer.GetTokenAsync)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> record = result!.Value;
        await Assert.That(record.Topic).IsEqualTo(topic);
        await Assert.That(record.Key).IsEqualTo("oauth-consumer-key");
        await Assert.That(record.Value).IsEqualTo("oauth-consumer-value");
    }

    [Test]
    public async Task AdminClient_WithOAuthBearer_SuccessfullyListsTopics()
    {
        string topic = await oauthKafka.CreateTestTopicAsync();

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithClientId("oauth-admin-client")
            .WithOAuthBearer(OAuthBearerKafkaContainer.GetTokenAsync)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        IReadOnlyList<Admin.TopicListing> topics = await adminClient.ListTopicsAsync();

        await Assert.That(topics.Count).IsGreaterThan(0);
        await Assert.That(topics.Select(t => t.Name)).Contains(topic);
    }

    [Test]
    public async Task ProduceAndConsume_OverOAuthBearer_RoundTripsSuccessfully()
    {
        string topic = await oauthKafka.CreateTestTopicAsync();
        string groupId = $"oauth-roundtrip-group-{Guid.NewGuid():N}";
        const string ExpectedKey = "oauth-roundtrip-key";
        const string ExpectedValue = "oauth-roundtrip-value";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithClientId("oauth-roundtrip-producer")
            .WithOAuthBearer(OAuthBearerKafkaContainer.GetTokenAsync)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata produceResult = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = ExpectedKey,
            Value = ExpectedValue
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithClientId("oauth-roundtrip-consumer")
            .WithGroupId(groupId)
            .WithOAuthBearer(OAuthBearerKafkaContainer.GetTokenAsync)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumeResult = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(produceResult.Topic).IsEqualTo(topic);
        await Assert.That(produceResult.Offset).IsGreaterThanOrEqualTo(0);

        await Assert.That(consumeResult).IsNotNull();
        ConsumeResult<string, string> record = consumeResult!.Value;
        await Assert.That(record.Key).IsEqualTo(ExpectedKey);
        await Assert.That(record.Value).IsEqualTo(ExpectedValue);
    }

    [Test]
    public async Task Producer_WithInvalidToken_ThrowsAuthenticationException()
    {
        // The token is well-formed and not expired from the client's perspective (so it is
        // transmitted), but its JWS exp claim is in the past, so the broker rejects it.
        await Assert.ThrowsAsync<Dekaf.Errors.AuthenticationException>(async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(oauthKafka.BootstrapServers)
                .WithClientId("oauth-invalid-producer")
                .WithOAuthBearer(_ => new ValueTask<OAuthBearerToken>(
                    OAuthBearerKafkaContainer.CreateServerRejectedToken(OAuthBearerKafkaContainer.Principal)))
                .WithAcks(Acks.All)
                // Authentication can never succeed; tight budgets stop the client from
                // burning the full default retry/delivery window before failing.
                .WithConnectionTimeout(TimeSpan.FromSeconds(5))
                .WithRequestTimeout(TimeSpan.FromSeconds(5))
                .WithDeliveryTimeout(TimeSpan.FromSeconds(10))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "any-topic",
                Key = "key",
                Value = "value"
            }, CancellationToken.None);
        });
    }

    [Test]
    public async Task Consumer_TokenEndpointTemporarilyUnavailable_KeepsReading(CancellationToken cancellationToken)
    {
        string topic = await oauthKafka.CreateTestTopicAsync();
        await using var tokenEndpoint = JwtBearerTokenEndpoint.Start(
            OAuthBearerKafkaContainer.CreateToken(OAuthBearerKafkaContainer.Principal));
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithOAuthBearer(OAuthBearerKafkaContainer.GetTokenAsync)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "key", "before", cancellationToken);

        var tokenLifetime = TimeSpan.FromSeconds(5);
        tokenEndpoint.TokenLifetime = tokenLifetime;

        // BuildAsync starts during an outage and waits for the endpoint to recover.
        tokenEndpoint.FailWith(HttpStatusCode.ServiceUnavailable);
        Task<IKafkaConsumer<string, string>> build = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithGroupId($"oauth-outage-{Guid.NewGuid():N}")
            .WithOAuthBearer(CreateUncachedConfig(tokenEndpoint))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken).AsTask();
        await tokenEndpoint.WaitForFailuresAsync(3, build, cancellationToken);
        tokenEndpoint.Recover();
        await using IKafkaConsumer<string, string> consumer = await build;

        consumer.Subscribe(topic);
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(first!.Value.Value).IsEqualTo("before");

        // Every broker connection closes during a second outage, as in a broker restart. The last
        // token expires first, because a valid one would still authenticate the new connections.
        tokenEndpoint.FailWith(HttpStatusCode.ServiceUnavailable);
        await Task.Delay(tokenLifetime + TimeSpan.FromSeconds(1), cancellationToken);
        await GetConnectionPool(consumer).CloseAllAsync();
        Task<ConsumeResult<string, string>?> next = consumer.ConsumeOneAsync(TimeSpan.FromSeconds(60), cancellationToken).AsTask();
        await tokenEndpoint.WaitForFailuresAsync(3, next, cancellationToken);
        tokenEndpoint.Recover();
        await producer.ProduceAsync(topic, "key", "after", cancellationToken);

        ConsumeResult<string, string>? second = await next;
        await Assert.That(second!.Value.Value).IsEqualTo("after");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Consumer_TokenRefreshFailsTemporarily_ReconnectsWithCurrentToken(
        bool endpointHangs,
        CancellationToken cancellationToken)
    {
        string topic = await oauthKafka.CreateTestTopicAsync();
        await using var tokenEndpoint = JwtBearerTokenEndpoint.Start(
            OAuthBearerKafkaContainer.CreateToken(OAuthBearerKafkaContainer.Principal));
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithOAuthBearer(OAuthBearerKafkaContainer.GetTokenAsync)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "key", "before", cancellationToken);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(oauthKafka.BootstrapServers)
            .WithGroupId($"oauth-refresh-{Guid.NewGuid():N}")
            .WithOAuthBearer(CreateUncachedConfig(tokenEndpoint))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(first!.Value.Value).IsEqualTo("before");

        // The endpoint does not recover, so only the current token can authenticate new connections.
        if (endpointHangs)
        {
            tokenEndpoint.StopAnswering();
        }
        else
        {
            tokenEndpoint.FailWith(HttpStatusCode.ServiceUnavailable);
        }

        await GetConnectionPool(consumer).CloseAllAsync();
        await producer.ProduceAsync(topic, "key", "after", cancellationToken);

        ConsumeResult<string, string>? second = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(60), cancellationToken);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Value.Value).IsEqualTo("after");
        await Assert.That(tokenEndpoint.FailureCount).IsGreaterThan(0);
    }

    [Test]
    public async Task Consumer_TokenEndpointRejectsTheClient_FailsWithoutRetry(CancellationToken cancellationToken)
    {
        await using var tokenEndpoint = JwtBearerTokenEndpoint.Start(
            OAuthBearerKafkaContainer.CreateToken(OAuthBearerKafkaContainer.Principal));
        tokenEndpoint.FailWith(HttpStatusCode.Unauthorized);

        Dekaf.Errors.AuthenticationException? exception = await Assert.That(async () =>
            {
                await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                    .WithBootstrapServers(oauthKafka.BootstrapServers)
                    .WithGroupId($"oauth-rejected-{Guid.NewGuid():N}")
                    .WithOAuthBearer(CreateUncachedConfig(tokenEndpoint))
                    .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                    .BuildAsync(cancellationToken);
            })
            .Throws<Dekaf.Errors.AuthenticationException>();

        await Assert.That(exception!.Message).Contains(nameof(HttpStatusCode.Unauthorized));
        await Assert.That(tokenEndpoint.RequestCount).IsEqualTo(1);
    }

    private static OAuthBearerConfig CreateUncachedConfig(JwtBearerTokenEndpoint tokenEndpoint)
    {
        return new OAuthBearerConfig
        {
            TokenEndpointUrl = tokenEndpoint.Url,
            ClientId = OAuthBearerKafkaContainer.Principal,
            ClientSecret = "secret",
            // Longer than the token lifetime, so every new connection requests a token.
            TokenRefreshBufferSeconds = 7200
        };
    }

    private static IConnectionPool GetConnectionPool(IKafkaConsumer<string, string> consumer)
    {
        return (IConnectionPool)typeof(KafkaConsumer<string, string>)
            .GetField("_connectionPool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
    }

    internal sealed class JwtBearerTokenEndpoint : IAsyncDisposable
    {
        private const int NoAnswer = -1;

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly OAuthBearerToken _token;
        private IReadOnlyDictionary<string, string>? _lastForm;
        private int _requestCount;
        private int _failureStatus;
        private int _failureCount;

        private JwtBearerTokenEndpoint(TcpListener listener, string url, OAuthBearerToken token)
        {
            _listener = listener;
            Url = url;
            _token = token;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string Url
        {
            get;
        }
        public TimeSpan TokenLifetime
        {
            get; set;
        } = TimeSpan.FromHours(1);
        public int RequestCount => Volatile.Read(ref _requestCount);
        public int FailureCount => Volatile.Read(ref _failureCount);
        public IReadOnlyDictionary<string, string> LastForm => _lastForm ?? throw new InvalidOperationException("No token request received");

        public void FailWith(HttpStatusCode status)
        {
            Volatile.Write(ref _failureCount, 0);
            Volatile.Write(ref _failureStatus, (int)status);
        }

        /// <summary>
        /// Accepts requests without answering them, until the client closes the connection.
        /// </summary>
        public void StopAnswering()
        {
            Volatile.Write(ref _failureCount, 0);
            Volatile.Write(ref _failureStatus, NoAnswer);
        }

        public void Recover()
        {
            Volatile.Write(ref _failureStatus, 0);
        }

        /// <summary>
        /// Waits until the endpoint has answered <paramref name="count"/> requests with the failure
        /// status. Ends early with the outcome of <paramref name="operation"/> when that gives up first.
        /// </summary>
        public async Task WaitForFailuresAsync(int count, Task operation, CancellationToken cancellationToken)
        {
            while (FailureCount < count)
            {
                if (operation.IsCompleted)
                {
                    await operation;
                    throw new InvalidOperationException("The operation completed during the token endpoint outage");
                }

                await Task.Delay(10, cancellationToken);
            }
        }

        public static JwtBearerTokenEndpoint Start(OAuthBearerToken token)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            return new JwtBearerTokenEndpoint(listener, $"http://127.0.0.1:{port}/token", token);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();

            try
            {
                await _acceptLoop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            _cts.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                try
                {
                    await HandleClientAsync(client, _cts.Token);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException
                    && !_cts.IsCancellationRequested)
                {
                    // The client abandoned this request; keep serving the next one.
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                HttpRequest request = await ReadHttpRequestAsync(stream, cancellationToken);
                _lastForm = ParseForm(request.Body);
                Interlocked.Increment(ref _requestCount);

                int failureStatus = Volatile.Read(ref _failureStatus);
                if (failureStatus == NoAnswer)
                {
                    Interlocked.Increment(ref _failureCount);
                    _ = await stream.ReadAsync(new byte[1], cancellationToken);
                    return;
                }

                string body = $$"""{"access_token":"{{_token.TokenValue}}","expires_in":{{(int)TokenLifetime.TotalSeconds}},"sub":"{{_token.PrincipalName}}"}""";
                byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                string statusLine = failureStatus == 0 ? "200 OK" : $"{failureStatus} {(HttpStatusCode)failureStatus}";
                byte[] headers = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {statusLine}\r\n" +
                    "Content-Type: application/json\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    "Connection: close\r\n\r\n");

                await stream.WriteAsync(headers, cancellationToken);
                await stream.WriteAsync(bodyBytes, cancellationToken);

                if (failureStatus != 0)
                {
                    Interlocked.Increment(ref _failureCount);
                }
            }
        }

        private static async Task<HttpRequest> ReadHttpRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            byte[] readBuffer = new byte[1024];
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                int read = await stream.ReadAsync(readBuffer, cancellationToken);
                if (read == 0)
                {
                    throw new InvalidOperationException("Token endpoint request ended before headers");
                }

                buffer.Write(readBuffer, 0, read);
                headerEnd = IndexOf(buffer.GetBuffer(), (int)buffer.Length, "\r\n\r\n"u8.ToArray());
            }

            byte[] requestBytes = buffer.ToArray();
            string headerText = Encoding.ASCII.GetString(requestBytes, 0, headerEnd);
            int contentLength = ParseContentLength(headerText);
            int bodyStart = headerEnd + 4;
            byte[] bodyBytes = new byte[contentLength];
            int bufferedBodyLength = Math.Min(contentLength, requestBytes.Length - bodyStart);
            if (bufferedBodyLength > 0)
            {
                Array.Copy(requestBytes, bodyStart, bodyBytes, 0, bufferedBodyLength);
            }

            int remaining = contentLength - bufferedBodyLength;
            while (remaining > 0)
            {
                int offset = contentLength - remaining;
                int read = await stream.ReadAsync(bodyBytes.AsMemory(offset, remaining), cancellationToken);
                if (read == 0)
                {
                    throw new InvalidOperationException("Token endpoint request ended before body");
                }

                remaining -= read;
            }

            return new HttpRequest(Encoding.UTF8.GetString(bodyBytes));
        }

        private static int ParseContentLength(string headerText)
        {
            foreach (string line in headerText.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    return int.Parse(line["Content-Length:".Length..].Trim());
                }
            }

            return 0;
        }

        private static int IndexOf(byte[] buffer, int length, byte[] marker)
        {
            for (int i = 0; i <= length - marker.Length; i++)
            {
                bool found = true;
                for (int j = 0; j < marker.Length; j++)
                {
                    if (buffer[i + j] != marker[j])
                    {
                        found = false;
                        break;
                    }
                }

                if (found)
                {
                    return i;
                }
            }

            return -1;
        }

        private static IReadOnlyDictionary<string, string> ParseForm(string body)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = pair.Split('=', 2);
                string key = DecodeFormValue(parts[0]);
                string value = parts.Length == 2 ? DecodeFormValue(parts[1]) : string.Empty;
                result[key] = value;
            }

            return result;
        }

        private static string DecodeFormValue(string value)
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        private readonly record struct HttpRequest(string Body);
    }
}
