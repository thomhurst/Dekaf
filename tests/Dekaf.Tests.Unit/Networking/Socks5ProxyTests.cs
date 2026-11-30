using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Networking;

public sealed class Socks5ProxyTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task ConnectAsync_ViaProxy_SendsBrokerHostnameAndPreservesTargetHost()
    {
        await using FakeSocks5Proxy proxy = FakeSocks5Proxy.Start();
        await using var connection = new KafkaConnection(
            "broker-1.internal.example",
            9093,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Socks5Proxy = new Socks5ProxyConfig { Host = "127.0.0.1", Port = proxy.Port }
            });

        await connection.ConnectAsync();
        FakeSocks5Proxy.Request request = await proxy.Completion.WaitAsync(s_timeout);

        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(request.AddressType).IsEqualTo((byte)0x03);
        await Assert.That(request.Host).IsEqualTo("broker-1.internal.example");
        await Assert.That(request.Port).IsEqualTo(9093);
        await Assert.That(request.OfferedMethods).IsEquivalentTo(new byte[] { 0x00 });
        await Assert.That(GetResolvedTargetHost(connection)).IsEqualTo("broker-1.internal.example");
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_IpLiteralBroker_UsesIPv4AddressType()
    {
        await using FakeSocks5Proxy proxy = FakeSocks5Proxy.Start();
        await using var connection = new KafkaConnection(
            "10.1.2.3",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Socks5Proxy = new Socks5ProxyConfig { Host = "127.0.0.1", Port = proxy.Port }
            });

        await connection.ConnectAsync();
        FakeSocks5Proxy.Request request = await proxy.Completion.WaitAsync(s_timeout);

        await Assert.That(request.AddressType).IsEqualTo((byte)0x01);
        await Assert.That(request.Host).IsEqualTo("10.1.2.3");
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_WithCredentials_PerformsUsernamePasswordAuth()
    {
        await using FakeSocks5Proxy proxy = FakeSocks5Proxy.Start(requireCredentials: ("alice", "s3cr\u00e9t"));
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Socks5Proxy = new Socks5ProxyConfig
                {
                    Host = "127.0.0.1",
                    Port = proxy.Port,
                    Username = "alice",
                    Password = "s3cr\u00e9t"
                }
            });

        await connection.ConnectAsync();
        FakeSocks5Proxy.Request request = await proxy.Completion.WaitAsync(s_timeout);

        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(request.OfferedMethods).IsEquivalentTo(new byte[] { 0x00, 0x02 });
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_WrongCredentials_ThrowsAuthenticationException()
    {
        await using FakeSocks5Proxy proxy = FakeSocks5Proxy.Start(requireCredentials: ("alice", "right"));
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Socks5Proxy = new Socks5ProxyConfig
                {
                    Host = "127.0.0.1",
                    Port = proxy.Port,
                    Username = "alice",
                    Password = "wrong"
                }
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<AuthenticationException>();
        await Assert.That(connection.IsConnected).IsFalse();
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_ProxyRequiresAuthButNoneConfigured_ThrowsAuthenticationException()
    {
        await using FakeSocks5Proxy proxy = FakeSocks5Proxy.Start(requireCredentials: ("alice", "pw"));
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Socks5Proxy = new Socks5ProxyConfig { Host = "127.0.0.1", Port = proxy.Port }
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<AuthenticationException>();
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_ConnectRefused_ThrowsRetriableSocketException()
    {
        await using FakeSocks5Proxy proxy = FakeSocks5Proxy.Start(connectReply: 0x05);
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Socks5Proxy = new Socks5ProxyConfig { Host = "127.0.0.1", Port = proxy.Port }
            });

        SocketException? exception = await Assert.That(() => connection.ConnectAsync().AsTask())
            .Throws<SocketException>();

        await Assert.That(exception!.SocketErrorCode).IsEqualTo(SocketError.ConnectionRefused);
        await Assert.That(connection.IsConnected).IsFalse();
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_StalledProxy_TimesOutAtConnectionSetupDeadline()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<Socket> accept = listener.AcceptSocketAsync();

        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(200),
                Socks5Proxy = new Socks5ProxyConfig { Host = "127.0.0.1", Port = port }
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<OperationCanceledException>();
        using Socket accepted = await accept.WaitAsync(s_timeout);
        await Assert.That(connection.IsConnected).IsFalse();
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_NonSocksPeer_ThrowsIOException()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task serve = Task.Run(async () =>
        {
            using Socket socket = await listener.AcceptSocketAsync();
            byte[] greeting = new byte[3];
            await socket.ReceiveAsync(greeting, SocketFlags.None);
            await socket.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n\r\n"), SocketFlags.None);
        });

        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Socks5Proxy = new Socks5ProxyConfig { Host = "127.0.0.1", Port = port }
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<IOException>();
        await serve.WaitAsync(s_timeout);
    }

    [Test]
    [Arguments("socks5://proxy.example:1081", "proxy.example", 1081, null, null)]
    [Arguments("socks5h://proxy.example", "proxy.example", 1080, null, null)]
    [Arguments("proxy.example:2000", "proxy.example", 2000, null, null)]
    [Arguments("SOCKS5://user:p%40ss@10.0.0.1:9050", "10.0.0.1", 9050, "user", "p@ss")]
    [Arguments("socks5://user@[::1]:1080", "::1", 1080, "user", null)]
    public async Task Parse_AcceptsSocks5Uris(string value, string host, int port, string? username, string? password)
    {
        Socks5ProxyConfig config = Socks5ProxyConfig.Parse(value);

        await Assert.That(config.Host).IsEqualTo(host);
        await Assert.That(config.Port).IsEqualTo(port);
        await Assert.That(config.Username).IsEqualTo(username);
        await Assert.That(config.Password).IsEqualTo(password);
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_FirstAddressDropsHandshake_UsesNextAddressAndPrefersIt()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        await using FakeSocks5Proxy proxy = FakeSocks5Proxy.Start();
        using var dropping = new TcpListener(IPAddress.IPv6Loopback, proxy.Port);
        dropping.Start();
        Task drop = Task.Run(async () =>
        {
            using Socket socket = await dropping.AcceptSocketAsync();
        });

        // The proxy name resolves to [::1] (accepts TCP, then hangs up) and 127.0.0.1 (healthy).
        var resolver = new ClientDnsEndpointResolver(new FixedDnsLookup(IPAddress.IPv6Loopback, IPAddress.Loopback));
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                DnsResolver = resolver,
                Socks5Proxy = new Socks5ProxyConfig { Host = "proxy.example", Port = proxy.Port }
            });

        await connection.ConnectAsync();
        await drop.WaitAsync(s_timeout);
        IReadOnlyList<ClientDnsEndpoint> next = await resolver.ResolveAsync(
            "proxy.example",
            proxy.Port,
            ClientDnsLookup.UseAllDnsIps,
            CancellationToken.None);

        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(next[0].Address).IsEqualTo(IPAddress.Loopback);
    }

    [Test]
    [Arguments("http://proxy.example:3128")]
    [Arguments("socks4://proxy.example:1080")]
    [Arguments("socks5://")]
    [Arguments("socks5://proxy.example:0")]
    public async Task Parse_RejectsNonSocks5Values(string value)
    {
        await Assert.That(() => Socks5ProxyConfig.Parse(value)).Throws<FormatException>();
    }

    [Test]
    public async Task Config_RejectsInvalidValues()
    {
        await Assert.That(() => new Socks5ProxyConfig { Host = " " }).Throws<ArgumentException>();
        await Assert.That(() => new Socks5ProxyConfig { Host = "p", Port = 0 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new Socks5ProxyConfig { Host = "p", Username = new string('u', 256) })
            .Throws<ArgumentException>();
        await Assert.That(() => new Socks5ProxyConfig { Host = "p", Password = new string('p', 256) })
            .Throws<ArgumentException>();
    }

    private static string? GetResolvedTargetHost(KafkaConnection connection)
    {
        FieldInfo field = typeof(KafkaConnection).GetField("_resolvedTargetHost", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (string?)field.GetValue(connection);
    }

    private sealed class FixedDnsLookup(params IPAddress[] addresses) : IDnsLookup
    {
        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(addresses);
        }

        public ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(new IPHostEntry { HostName = host, AddressList = addresses });
        }
    }

    /// <summary>
    /// Minimal SOCKS5 server: negotiates, records the CONNECT request, replies, then acts as the
    /// broker for the ApiVersions handshake so the connection reaches the connected state.
    /// </summary>
    private sealed class FakeSocks5Proxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly (string Username, string Password)? _credentials;
        private readonly byte _connectReply;
        private readonly TaskCompletionSource<Request> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _serveTask;
        private Socket? _socket;

        private FakeSocks5Proxy((string, string)? credentials, byte connectReply)
        {
            _credentials = credentials;
            _connectReply = connectReply;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _serveTask = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Task<Request> Completion => _completion.Task;

        public static FakeSocks5Proxy Start((string, string)? requireCredentials = null, byte connectReply = 0x00)
        {
            return new FakeSocks5Proxy(requireCredentials, connectReply);
        }

        private async Task ServeAsync()
        {
            try
            {
                _socket = await _listener.AcceptSocketAsync();
                var stream = new NetworkStream(_socket, ownsSocket: false);

                byte[] header = await ReadAsync(stream, 2);
                byte[] methods = await ReadAsync(stream, header[1]);
                byte selected = _credentials is null
                    ? (byte)0x00
                    : Array.IndexOf(methods, (byte)0x02) >= 0 ? (byte)0x02 : (byte)0xFF;
                await stream.WriteAsync(new byte[] { 0x05, selected });
                if (selected == 0xFF)
                {
                    _completion.TrySetResult(new Request(methods, 0, string.Empty, 0));
                    return;
                }

                if (selected == 0x02)
                {
                    await ReadAsync(stream, 1);
                    string username = Encoding.UTF8.GetString(await ReadAsync(stream, (await ReadAsync(stream, 1))[0]));
                    string password = Encoding.UTF8.GetString(await ReadAsync(stream, (await ReadAsync(stream, 1))[0]));
                    bool ok = username == _credentials!.Value.Username && password == _credentials.Value.Password;
                    await stream.WriteAsync(new byte[] { 0x01, ok ? (byte)0x00 : (byte)0x01 });
                    if (!ok)
                    {
                        _completion.TrySetResult(new Request(methods, 0, string.Empty, 0));
                        return;
                    }
                }

                byte[] connect = await ReadAsync(stream, 4);
                byte addressType = connect[3];
                string host = addressType switch
                {
                    0x01 => new IPAddress(await ReadAsync(stream, 4)).ToString(),
                    0x04 => new IPAddress(await ReadAsync(stream, 16)).ToString(),
                    _ => Encoding.UTF8.GetString(await ReadAsync(stream, (await ReadAsync(stream, 1))[0]))
                };
                int port = BinaryPrimitives.ReadUInt16BigEndian(await ReadAsync(stream, 2));
                var request = new Request(methods, addressType, host, port);

                // Reply with a domain-typed bound address to exercise variable-length parsing.
                byte[] bound = Encoding.ASCII.GetBytes("bound.proxy");
                byte[] reply = new byte[5 + bound.Length + 2];
                reply[0] = 0x05;
                reply[1] = _connectReply;
                reply[3] = 0x03;
                reply[4] = (byte)bound.Length;
                bound.CopyTo(reply, 5);
                await stream.WriteAsync(reply);
                _completion.TrySetResult(request);

                if (_connectReply == 0x00)
                {
                    await AnswerApiVersionsAsync(stream);
                }
            }
            catch (Exception ex)
            {
                _completion.TrySetException(ex);
            }
        }

        private static async Task AnswerApiVersionsAsync(NetworkStream stream)
        {
            byte[] length = await ReadAsync(stream, sizeof(int));
            byte[] requestBytes = await ReadAsync(stream, BinaryPrimitives.ReadInt32BigEndian(length));

            var body = new ArrayBufferWriter<byte>();
            var writer = new KafkaProtocolWriter(body);
            writer.WriteInt16(0);
            writer.WriteUnsignedVarInt(2);
            writer.WriteInt16((short)ApiKey.ApiVersions);
            writer.WriteInt16(0);
            writer.WriteInt16(3);
            writer.WriteEmptyTaggedFields();
            writer.WriteInt32(0);
            writer.WriteEmptyTaggedFields();

            byte[] response = new byte[sizeof(int) * 2 + body.WrittenCount];
            BinaryPrimitives.WriteInt32BigEndian(response, response.Length - sizeof(int));
            BinaryPrimitives.WriteInt32BigEndian(
                response.AsSpan(sizeof(int)),
                BinaryPrimitives.ReadInt32BigEndian(requestBytes.AsSpan(4)));
            body.WrittenSpan.CopyTo(response.AsSpan(sizeof(int) * 2));
            await stream.WriteAsync(response);
        }

        private static async Task<byte[]> ReadAsync(NetworkStream stream, int count)
        {
            byte[] buffer = new byte[count];
            await stream.ReadExactlyAsync(buffer);
            return buffer;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _socket?.Dispose();
            try
            {
                await _serveTask.WaitAsync(s_timeout);
            }
            catch
            {
                // The serve loop observes the closed socket; its outcome is reported via Completion.
            }
        }

        public sealed record Request(byte[] OfferedMethods, byte AddressType, string Host, int Port);
    }
}
