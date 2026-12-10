using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Text;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Networking;

public sealed partial class KafkaConnectionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OAuthBearerExchange_WhenBrokerRejectsToken_NextConnectionUsesNewToken(bool rejectWithChallenge)
    {
        // The authenticator checks expiry against the real clock.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var handler = new SequencedOAuthTokenHandler("rejected-token", "fresh-token");
        using var httpClient = new HttpClient(handler);
        using var provider = new OAuthBearerTokenProvider(
            CreateConnectionOAuthConfig(),
            httpClient,
            () => now,
            OAuthBearerTokenProvider.DefaultRefreshTimeout);
        // The connection pool shares one provider between connections in the same way.
        var options = new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.OAuthBearer,
            OAuthBearerTokenProvider = provider.GetTokenAsync
        };

        await using var first = new KafkaConnection("localhost", 9092, options: options);
        await using var firstBroker = new ScriptedSaslBrokerStream(rejectFirst: true, rejectWithChallenge);
        SetPrivateField(first, "_stream", firstBroker);
        await Assert.That(async () => await InvokePerformSaslExchangeAsync(first)).Throws<AuthenticationException>();

        now += OAuthBearerTokenProvider.RefreshRetryInterval;
        await using var second = new KafkaConnection("localhost", 9092, options: options);
        await using var secondBroker = new ScriptedSaslBrokerStream(rejectFirst: false, rejectWithChallenge);
        SetPrivateField(second, "_stream", secondBroker);
        await InvokePerformSaslExchangeAsync(second);

        await Assert.That(firstBroker.SentTokens).IsEquivalentTo(["rejected-token"]);
        await Assert.That(secondBroker.SentTokens).IsEquivalentTo(["fresh-token"]);
        await Assert.That(handler.RequestCount).IsEqualTo(2);
    }

    [Test]
    public async Task OAuthBearerExchange_WhenBrokerAcceptsToken_KeepsCachedToken()
    {
        var handler = new SequencedOAuthTokenHandler("accepted-token", "unused-token");
        using var httpClient = new HttpClient(handler);
        using var provider = new OAuthBearerTokenProvider(CreateConnectionOAuthConfig(), httpClient);
        var options = new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.OAuthBearer,
            OAuthBearerTokenProvider = provider.GetTokenAsync
        };

        for (int i = 0; i < 2; i++)
        {
            await using var connection = new KafkaConnection("localhost", 9092, options: options);
            await using var broker = new ScriptedSaslBrokerStream(rejectFirst: false, rejectWithChallenge: false);
            SetPrivateField(connection, "_stream", broker);
            await InvokePerformSaslExchangeAsync(connection);
            await Assert.That(broker.SentTokens).IsEquivalentTo(["accepted-token"]);
        }

        await Assert.That(handler.RequestCount).IsEqualTo(1);
    }

    private static async Task InvokePerformSaslExchangeAsync(KafkaConnection connection)
    {
        object? result = typeof(KafkaConnection)
            .GetMethod("PerformSaslExchangeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, [CancellationToken.None]);
        await (ValueTask<long>)result!;
    }

    private sealed class SequencedOAuthTokenHandler(params string[] tokens) : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string token = tokens[Interlocked.Increment(ref _requestCount) - 1];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"access_token":"{{token}}","expires_in":3600,"sub":"test-user"}""")
            });
        }
    }

    /// <summary>
    /// Answers SaslHandshake v1 and SaslAuthenticate v2 requests like a broker, rejecting the first
    /// token it receives when asked to, either with an error code or with an RFC 7628 error challenge.
    /// </summary>
    private sealed class ScriptedSaslBrokerStream(bool rejectFirst, bool rejectWithChallenge) : Stream
    {
        private const string BearerPrefix = "auth=Bearer ";
        private readonly MemoryStream _responses = new();
        private int _authenticateCount;

        public List<string> SentTokens
        {
            get;
        } = [];

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get
            {
                throw new NotSupportedException();
            }
            set
            {
                throw new NotSupportedException();
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadOnlySpan<byte> frame = buffer.Span;
            var apiKey = (ApiKey)BinaryPrimitives.ReadInt16BigEndian(frame[4..]);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(frame[8..]);
            byte[] response = apiKey switch
            {
                ApiKey.SaslHandshake => HandshakeResponse(correlationId),
                ApiKey.SaslAuthenticate => AuthenticateResponse(correlationId, frame),
                _ => throw new InvalidOperationException($"Unexpected request {apiKey}")
            };

            long readPosition = _responses.Position;
            _responses.Seek(0, SeekOrigin.End);
            _responses.Write(response);
            _responses.Position = readPosition;
            return ValueTask.CompletedTask;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new ValueTask<int>(_responses.Read(buffer.Span));
        }

        private static byte[] HandshakeResponse(int correlationId)
        {
            var body = new List<byte>();
            AppendInt32(body, correlationId);
            AppendInt16(body, (short)ErrorCode.None);
            AppendInt32(body, 1);
            byte[] mechanism = Encoding.UTF8.GetBytes("OAUTHBEARER");
            AppendInt16(body, (short)mechanism.Length);
            body.AddRange(mechanism);
            return Frame(body);
        }

        private byte[] AuthenticateResponse(int correlationId, ReadOnlySpan<byte> request)
        {
            string text = Encoding.UTF8.GetString(request);
            int tokenStart = text.IndexOf(BearerPrefix, StringComparison.Ordinal);
            bool isInitialResponse = tokenStart >= 0;
            if (isInitialResponse)
            {
                tokenStart += BearerPrefix.Length;
                SentTokens.Add(text[tokenStart..text.IndexOf('\x01', tokenStart)]);
            }

            bool reject = rejectFirst && _authenticateCount++ == 0;
            ErrorCode errorCode = reject && !rejectWithChallenge ? ErrorCode.SaslAuthenticationFailed : ErrorCode.None;
            byte[] authBytes = reject && rejectWithChallenge
                ? Encoding.UTF8.GetBytes("""{"status":"invalid_token"}""")
                : [];

            var body = new List<byte>();
            AppendInt32(body, correlationId);
            body.Add(0); // Response header tagged fields
            AppendInt16(body, (short)errorCode);
            body.Add(0); // Null error message
            body.Add((byte)(authBytes.Length + 1));
            body.AddRange(authBytes);
            AppendInt32(body, 0); // Session lifetime (int64), high bits
            AppendInt32(body, 0);
            body.Add(0); // Body tagged fields
            return Frame(body);
        }

        private static byte[] Frame(List<byte> body)
        {
            byte[] frame = new byte[body.Count + 4];
            BinaryPrimitives.WriteInt32BigEndian(frame, body.Count);
            body.CopyTo(frame, 4);
            return frame;
        }

        private static void AppendInt16(List<byte> target, short value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteInt16BigEndian(bytes, value);
            target.AddRange(bytes);
        }

        private static void AppendInt32(List<byte> target, int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            target.AddRange(bytes);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return _responses.Read(buffer, offset, count);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }
    }
}
