using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Networking;

public sealed class Socks5ProxyTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task ConnectAsync_ViaProxy_SendsBrokerHostnameAndPreservesTargetHost()
    {
        await using var proxy = FakeSocks5Proxy.Start();
        await using var connection = new KafkaConnection(
            "broker-1.internal.example",
            9093,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5h://127.0.0.1:{proxy.Port}")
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
    public async Task ConnectAsync_ViaSocks5Scheme_StillSendsHostnameForProxyResolution()
    {
        await using var proxy = FakeSocks5Proxy.Start();
        await using var connection = new KafkaConnection(
            "broker-1.internal.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5://127.0.0.1:{proxy.Port}")
            });

        await connection.ConnectAsync();
        FakeSocks5Proxy.Request request = await proxy.Completion.WaitAsync(s_timeout);

        await Assert.That(request.AddressType).IsEqualTo((byte)0x03);
        await Assert.That(request.Host).IsEqualTo("broker-1.internal.example");
    }

    [Test]
    [Arguments(65537)]
    [Arguments(-1)]
    public async Task ConnectAsync_ViaProxy_OutOfRangeBrokerPort_ThrowsBeforeContactingProxy(int port)
    {
        await using var proxy = FakeSocks5Proxy.Start();
        await using var connection = new KafkaConnection(
            "broker.example",
            port,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5h://127.0.0.1:{proxy.Port}")
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<ArgumentOutOfRangeException>();
        await Assert.That(proxy.Completion.IsCompleted).IsFalse();
    }

    [Test]
    [Arguments(0)]
    [Arguments(9092)]
    [Arguments(65535)]
    public async Task ConnectAsync_ViaProxy_IpLiteralBroker_UsesIPv4AddressType(int port)
    {
        await using var proxy = FakeSocks5Proxy.Start();
        await using var connection = new KafkaConnection(
            "10.1.2.3",
            port,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5h://127.0.0.1:{proxy.Port}")
            });

        await connection.ConnectAsync();
        FakeSocks5Proxy.Request request = await proxy.Completion.WaitAsync(s_timeout);

        await Assert.That(request.AddressType).IsEqualTo((byte)0x01);
        await Assert.That(request.Host).IsEqualTo("10.1.2.3");
        await Assert.That(request.Port).IsEqualTo(port);
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_WithCredentials_PerformsUsernamePasswordAuth()
    {
        var credentials = new NetworkCredential("alice", "s3cr\u00e9t");
        await using var proxy = FakeSocks5Proxy.Start(
            requireCredentials: ("alice", "s3cr\u00e9t"),
            onGreeting: () => credentials.Password = new string('p', 256));
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5h://ignored:wrong@127.0.0.1:{proxy.Port}")
                {
                    Credentials = credentials
                }
            });

        await connection.ConnectAsync();
        FakeSocks5Proxy.Request request = await proxy.Completion.WaitAsync(s_timeout);

        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(request.OfferedMethods).IsEquivalentTo(new byte[] { 0x00, 0x02 });
    }

    [Test]
    [Arguments(0, 6)]
    [Arguments(256, 6)]
    [Arguments(5, 256)]
    public async Task ConnectAsync_ViaProxy_ExplicitCredentials_OverrideInvalidUriCredentials(int usernameLength, int passwordLength)
    {
        await using var proxy = FakeSocks5Proxy.Start(requireCredentials: ("alice", "secret"));
        string username = new('u', usernameLength);
        string password = new('p', passwordLength);
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5h://{username}:{password}@127.0.0.1:{proxy.Port}")
                {
                    Credentials = new NetworkCredential("alice", "secret")
                }
            });

        await connection.ConnectAsync();
        FakeSocks5Proxy.Request request = await proxy.Completion.WaitAsync(s_timeout);

        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(request.OfferedMethods).IsEquivalentTo(new byte[] { 0x00, 0x02 });
    }

    [Test]
    [Arguments(0, 6)]
    [Arguments(256, 6)]
    [Arguments(5, 256)]
    public async Task Handshake_InvalidUriCredentials_RejectsBeforeIo(int usernameLength, int passwordLength)
    {
        string username = new('u', usernameLength);
        string password = new('p', passwordLength);
        var config = new ProxyConfig($"socks5h://{username}:{password}@proxy.example");
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        AuthenticationException? exception = await Assert.That(() => Socks5Handshake.ConnectAsync(socket, config, "broker.example", 9092, CancellationToken.None).AsTask())
            .Throws<AuthenticationException>();

        await Assert.That(((ArgumentException)exception!.InnerException!).ParamName).IsEqualTo(nameof(ProxyConfig.Uri));
    }

    [Test]
    [Arguments(0, 6)]
    [Arguments(256, 6)]
    [Arguments(5, 256)]
    public async Task InitializeAsync_ViaProxy_InvalidUriCredentials_FailsFatallyWithoutContactingProxy(
        int usernameLength, int passwordLength)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string username = new('u', usernameLength);
        string password = new('p', passwordLength);
        await using var pool = new ConnectionPool(connectionOptions: new ConnectionOptions
        {
            ConnectionTimeout = s_timeout,
            Proxy = new ProxyConfig($"socks5h://{username}:{password}@127.0.0.1:{port}")
        });
        await using var manager = new MetadataManager(pool, ["broker.example:9092"], new MetadataOptions
        {
            EnableBackgroundRefresh = false,
            InitTimeoutMs = (int)s_timeout.TotalMilliseconds
        });

        // A setup error would be retried until InitTimeoutMs. A fatal authentication failure surfaces at once.
        AuthenticationException? exception = await Assert.That(() => manager.InitializeAsync().AsTask().WaitAsync(s_timeout))
            .Throws<AuthenticationException>();

        await Assert.That(exception!.InnerException).IsTypeOf<ArgumentException>();
        await Assert.That(listener.Pending()).IsFalse();
    }

    [Test]
    [Arguments("socks5h://@127.0.0.1")]
    [Arguments("socks5h://:@127.0.0.1")]
    [Arguments("socks5h://:secret@127.0.0.1")]
    public async Task Handshake_EmptyUriUsername_RejectsInsteadOfOfferingNoAuthentication(string uri)
    {
        var config = new ProxyConfig(uri);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        AuthenticationException? exception = await Assert.That(() => Socks5Handshake.ConnectAsync(socket, config, "broker.example", 9092, CancellationToken.None).AsTask())
            .Throws<AuthenticationException>();

        await Assert.That(config.Username).IsEqualTo(string.Empty);
        await Assert.That(((ArgumentException)exception!.InnerException!).ParamName).IsEqualTo(nameof(ProxyConfig.Uri));
    }

    [Test]
    [Arguments("socks5h://127.0.0.1")]
    [Arguments("socks5h://127.0.0.1/path@x")]
    [Arguments("socks5h://127.0.0.1?q=a@b")]
    [Arguments("socks5h://127.0.0.1#a@b")]
    public async Task ProxyConfig_NoUserInfo_OffersNoAuthentication(string uri)
    {
        var config = new ProxyConfig(uri);

        await Assert.That(config.Username).IsNull();
        await Assert.That(config.Password).IsNull();
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_WrongCredentials_ThrowsAuthenticationException()
    {
        await using var proxy = FakeSocks5Proxy.Start(requireCredentials: ("alice", "right"));
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5h://127.0.0.1:{proxy.Port}")
                {
                    Credentials = new NetworkCredential("alice", "wrong")
                }
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<AuthenticationException>();
        await Assert.That(connection.IsConnected).IsFalse();
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_ProxyRequiresAuthButNoneConfigured_ThrowsAuthenticationException()
    {
        await using var proxy = FakeSocks5Proxy.Start(requireCredentials: ("alice", "pw"));
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5h://127.0.0.1:{proxy.Port}")
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<AuthenticationException>();
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_ConnectRefused_ThrowsRetriableSocketException()
    {
        await using var proxy = FakeSocks5Proxy.Start(connectReply: 0x05);
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                Proxy = new ProxyConfig($"socks5h://127.0.0.1:{proxy.Port}")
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
                Proxy = new ProxyConfig($"socks5h://127.0.0.1:{port}")
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<OperationCanceledException>();
        using Socket accepted = await accept.WaitAsync(s_timeout);
        await Assert.That(connection.IsConnected).IsFalse();
    }

    [Test]
    public async Task Handshake_CancelAfterConnectRequest_ThrowsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await using var proxy = FakeSocks5Proxy.Start(onConnect: cancellation.Cancel);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var config = new ProxyConfig($"socks5h://127.0.0.1:{proxy.Port}");

        OperationCanceledException? exception = await Assert.That(() => Socks5Handshake.ConnectAsync(
                socket, config, "broker.example", 9092, cancellation.Token).AsTask().WaitAsync(s_timeout))
            .Throws<OperationCanceledException>();

        await Assert.That(exception!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(socket.SafeHandle.IsClosed).IsTrue();
    }

    [Test]
    public async Task Handshake_CancelAfterSuccess_DoesNotDisposeHandedOffSocket()
    {
        using var cancellation = new CancellationTokenSource();
        await using var proxy = FakeSocks5Proxy.Start();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var config = new ProxyConfig($"socks5h://127.0.0.1:{proxy.Port}");

        await Socks5Handshake.ConnectAsync(socket, config, "broker.example", 9092, cancellation.Token)
            .AsTask().WaitAsync(s_timeout);
        cancellation.Cancel();

        await Assert.That(socket.SafeHandle.IsClosed).IsFalse();
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_NonSocksPeer_ThrowsIOException()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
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
                Proxy = new ProxyConfig($"socks5h://127.0.0.1:{port}")
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<IOException>();
        await serve.WaitAsync(s_timeout);
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_FirstAddressDropsHandshake_UsesNextAddressAndPrefersIt()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        await using var proxy = FakeSocks5Proxy.Start();
        using var dropping = new TcpListener(IPAddress.IPv6Loopback, proxy.Port);
        dropping.Start();
        var drop = Task.Run(async () =>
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
                Proxy = new ProxyConfig($"socks5h://proxy.example:{proxy.Port}")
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
    [Arguments((byte)0x03)]
    [Arguments((byte)0x04)]
    [Arguments((byte)0x05)]
    public async Task ConnectAsync_ViaProxy_FirstAddressRejectsConnect_UsesNextAddressAndPrefersIt(byte reply)
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        await using var healthy = FakeSocks5Proxy.Start();
        await using var rejecting = FakeSocks5Proxy.Start(
            connectReply: reply, bindAddress: IPAddress.IPv6Loopback, port: healthy.Port);
        var resolver = new ClientDnsEndpointResolver(new FixedDnsLookup(IPAddress.IPv6Loopback, IPAddress.Loopback));
        await using var connection = new KafkaConnection(
            "broker.example", 9092, options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                DnsResolver = resolver,
                Proxy = new ProxyConfig($"socks5h://proxy.example:{healthy.Port}")
            });

        await connection.ConnectAsync();
        FakeSocks5Proxy.Request rejected = await rejecting.Completion.WaitAsync(s_timeout);
        FakeSocks5Proxy.Request accepted = await healthy.Completion.WaitAsync(s_timeout);
        IReadOnlyList<ClientDnsEndpoint> next = await resolver.ResolveAsync(
            "proxy.example", healthy.Port, ClientDnsLookup.UseAllDnsIps, CancellationToken.None);

        await Assert.That(rejected.Host).IsEqualTo("broker.example");
        await Assert.That(accepted.Host).IsEqualTo("broker.example");
        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(next[0].Address).IsEqualTo(IPAddress.Loopback);
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_AllAddressesRejectConnect_ThrowsLastReplyError()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        await using var last = FakeSocks5Proxy.Start(connectReply: 0x05);
        await using var first = FakeSocks5Proxy.Start(
            connectReply: 0x04, bindAddress: IPAddress.IPv6Loopback, port: last.Port);
        var resolver = new ClientDnsEndpointResolver(new FixedDnsLookup(IPAddress.IPv6Loopback, IPAddress.Loopback));
        await using var connection = new KafkaConnection(
            "broker.example", 9092, options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                DnsResolver = resolver,
                Proxy = new ProxyConfig($"socks5h://proxy.example:{last.Port}")
            });

        SocketException? exception = await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<SocketException>();
        await first.Completion.WaitAsync(s_timeout);
        await last.Completion.WaitAsync(s_timeout);
        IReadOnlyList<ClientDnsEndpoint> next = await resolver.ResolveAsync(
            "proxy.example", last.Port, ClientDnsLookup.UseAllDnsIps, CancellationToken.None);

        await Assert.That(exception!.SocketErrorCode).IsEqualTo(SocketError.ConnectionRefused);
        await Assert.That(connection.IsConnected).IsFalse();
        await Assert.That(next[0].Address).IsEqualTo(IPAddress.IPv6Loopback);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConnectAsync_ViaProxy_FirstAddressRejectsAuthentication_DoesNotTryNextAddress(bool supplyCredentials)
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        int laterGreetings = 0;
        await using var healthy = FakeSocks5Proxy.Start(onGreeting: () => Interlocked.Increment(ref laterGreetings));
        await using var rejecting = FakeSocks5Proxy.Start(
            requireCredentials: ("alice", "correct"), bindAddress: IPAddress.IPv6Loopback, port: healthy.Port);
        var resolver = new ClientDnsEndpointResolver(new FixedDnsLookup(IPAddress.IPv6Loopback, IPAddress.Loopback));
        await using var connection = new KafkaConnection(
            "broker.example", 9092, options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                DnsResolver = resolver,
                Proxy = new ProxyConfig($"socks5h://proxy.example:{healthy.Port}")
                {
                    Credentials = supplyCredentials ? new NetworkCredential("alice", "wrong") : null
                }
            });

        await Assert.That(() => connection.ConnectAsync().AsTask()).Throws<AuthenticationException>();
        await rejecting.Completion.WaitAsync(s_timeout);

        await Assert.That(connection.IsConnected).IsFalse();
        await Assert.That(laterGreetings).IsEqualTo(0);
    }

    [Test]
    [Arguments("socks5://proxy.example:1081", "proxy.example", 1081, null, null)]
    [Arguments("socks5h://proxy.example", "proxy.example", 1080, null, null)]
    [Arguments("SOCKS5://user:p%40ss@10.0.0.1:9050", "10.0.0.1", 9050, "user", "p@ss")]
    [Arguments("socks5h://user@[::1]:1080", "::1", 1080, "user", null)]
    public async Task ProxyConfig_AcceptsSocks5Uris(string value, string host, int port, string? username, string? password)
    {
        var config = new ProxyConfig(value);

        await Assert.That(config.Host).IsEqualTo(host);
        await Assert.That(config.Port).IsEqualTo(port);
        await Assert.That(config.Username).IsEqualTo(username);
        await Assert.That(config.Password).IsEqualTo(password);
        await Assert.That(new ProxyConfig(new Uri(value)).Uri).IsEqualTo(config.Uri);
    }

    [Test]
    [Arguments("http://proxy.example:3128")]
    [Arguments("socks4://proxy.example:1080")]
    [Arguments("socks5://")]
    [Arguments("socks5://proxy.example:0")]
    [Arguments("proxy.example:1080")]
    [Arguments("not a uri")]
    public async Task ProxyConfig_RejectsUnsupportedOrInvalidUris(string value)
    {
        await Assert.That(() => new ProxyConfig(value)).Throws<ArgumentException>();
    }

    [Test]
    public async Task ProxyConfig_RejectsRelativeUriAndInvalidCredentials()
    {
        await Assert.That(() => new ProxyConfig(new Uri("/proxy", UriKind.Relative))).Throws<ArgumentException>();
        await Assert.That(() => new ProxyConfig("socks5h://p") { Credentials = new NetworkCredential("", "pw") })
            .Throws<ArgumentException>();
        await Assert.That(() => new ProxyConfig("socks5h://p") { Credentials = new NetworkCredential(new string('u', 256), "pw") })
            .Throws<ArgumentException>();
        await Assert.That(() => new ProxyConfig("socks5h://p") { Credentials = new NetworkCredential("u", new string('p', 256)) })
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Handshake_MutatedOversizedCredentials_RejectsBeforeIo(bool mutateUsername)
    {
        var credentials = new NetworkCredential("alice", "pw");
        var config = new ProxyConfig("socks5h://proxy.example") { Credentials = credentials };
        if (mutateUsername)
        {
            credentials.UserName = new string('u', 256);
        }
        else
        {
            credentials.Password = new string('p', 256);
        }

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        AuthenticationException? exception = await Assert.That(() => Socks5Handshake.ConnectAsync(socket, config, "broker.example", 9092, CancellationToken.None).AsTask())
            .Throws<AuthenticationException>();
        await Assert.That(((ArgumentException)exception!.InnerException!).ParamName).IsEqualTo(nameof(ProxyConfig.Credentials));
    }

    [Test]
    public async Task ConnectAsync_ViaProxy_CredentialsInvalidatedDuringSetup_ThrowsAuthenticationException()
    {
        // Preflight sees valid credentials. They become unsendable while the proxy host resolves,
        // so only the handshake's revalidation can catch them.
        await using var proxy = FakeSocks5Proxy.Start(requireCredentials: ("alice", "secret"));
        var credentials = new NetworkCredential("alice", "secret");
        var lookup = new MutatingDnsLookup(() => credentials.UserName = new string('u', 256), IPAddress.Loopback);
        await using var connection = new KafkaConnection(
            "broker.example",
            9092,
            options: new ConnectionOptions
            {
                ConnectionTimeout = s_timeout,
                DnsResolver = new ClientDnsEndpointResolver(lookup),
                Proxy = new ProxyConfig($"socks5h://proxy.example:{proxy.Port}") { Credentials = credentials }
            });

        AuthenticationException? exception = await Assert.That(() => connection.ConnectAsync().AsTask())
            .Throws<AuthenticationException>();

        await Assert.That(exception!.InnerException).IsTypeOf<ArgumentException>();
        await Assert.That(lookup.InvocationCount).IsEqualTo(1);
        await Assert.That(connection.IsConnected).IsFalse();
    }

    [Test]
    public async Task ProxyConfig_ExplicitCredentials_TakePrecedenceOverUserInfo()
    {
        var config = new ProxyConfig("socks5h://uri-user:uri-pw@proxy.example")
        {
            Credentials = new NetworkCredential("explicit-user", "explicit-pw")
        };

        await Assert.That(config.Username).IsEqualTo("explicit-user");
        await Assert.That(config.Password).IsEqualTo("explicit-pw");
    }
    private static string? GetResolvedTargetHost(KafkaConnection connection)
    {
        FieldInfo field = typeof(KafkaConnection).GetField("_resolvedTargetHost", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (string?)field.GetValue(connection);
    }

    private sealed class MutatingDnsLookup(Action onLookup, params IPAddress[] addresses) : IDnsLookup
    {
        public int InvocationCount
        {
            get; private set;
        }

        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            InvocationCount++;
            onLookup();
            return ValueTask.FromResult(addresses);
        }

        public ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Canonical DNS was not requested.");
        }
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
        private readonly Action? _onGreeting;
        private readonly Action? _onConnect;
        private readonly TaskCompletionSource<Request> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _serveTask;
        private Socket? _socket;

        private FakeSocks5Proxy((string, string)? credentials, byte connectReply, Action? onGreeting, Action? onConnect,
            IPAddress? bindAddress, int port)
        {
            _credentials = credentials;
            _connectReply = connectReply;
            _onGreeting = onGreeting;
            _onConnect = onConnect;
            _listener = new TcpListener(bindAddress ?? IPAddress.Loopback, port);
            _listener.Start();
            _serveTask = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Task<Request> Completion => _completion.Task;

        public static FakeSocks5Proxy Start((string, string)? requireCredentials = null, byte connectReply = 0x00,
            Action? onGreeting = null, Action? onConnect = null, IPAddress? bindAddress = null, int port = 0)
        {
            return new FakeSocks5Proxy(requireCredentials, connectReply, onGreeting, onConnect, bindAddress, port);
        }

        private async Task ServeAsync()
        {
            try
            {
                _socket = await _listener.AcceptSocketAsync();
                var stream = new NetworkStream(_socket, ownsSocket: false);

                byte[] header = await ReadAsync(stream, 2);
                byte[] methods = await ReadAsync(stream, header[1]);
                _onGreeting?.Invoke();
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
                _onConnect?.Invoke();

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

            // Some tests intentionally never connect, so nobody awaits their proxy completion.
            _ = _completion.Task.Exception;
        }

        public sealed record Request(byte[] OfferedMethods, byte AddressType, string Host, int Port);
    }
}
