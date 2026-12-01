using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Dekaf.Metadata;
using Dekaf.Networking;

namespace Dekaf.Tests.Unit.Metadata;

public sealed class MetadataProxyTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ResolveBootstrapEndpointsAsync_OmittedOptions_InheritsPoolDnsRouting(bool useProxy, bool wrapPool)
    {
        await using var pool = new ConnectionPool(
            connectionOptions: new ConnectionOptions
            {
                Proxy = useProxy ? new ProxyConfig("socks5h://proxy.example") : null
            });
        IConnectionPool transport = wrapPool ? new PoolWrapper(pool) : pool;

        // A literal makes the local-resolution path deterministic: it produces an address,
        // while proxy routing must preserve the original endpoint with no resolved address.
        await using var manager = new MetadataManager(transport, ["127.0.0.1:9092"]);

        List<(string Host, int Port, IPAddress? Address)> endpoints =
            await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None);

        await Assert.That(endpoints.Count).IsEqualTo(1);
        await Assert.That(endpoints[0].Host).IsEqualTo("127.0.0.1");
        await Assert.That(endpoints[0].Port).IsEqualTo(9092);
        if (useProxy)
        {
            await Assert.That(endpoints[0].Address).IsNull();
        }
        else
        {
            await Assert.That(endpoints[0].Address).IsEqualTo(IPAddress.Loopback);
        }
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, false, true)]
    [Arguments(true, true, true)]
    public async Task ResolveBootstrapEndpointsAsync_ExplicitOptions_InheritsProxyRoutingAndPreservesSettings(
        bool useProxy, bool wrapPool, bool suppliedProxyRouting)
    {
        var lookup = new FailingProxyDnsLookup(emptyAddresses: true);
        var suppliedOptions = new MetadataOptions
        {
            DnsResolver = new ClientDnsEndpointResolver(lookup),
            ResolveDnsThroughProxy = suppliedProxyRouting,
            EnableBackgroundRefresh = false,
            InitTimeoutMs = 1234,
            MaxInitRetries = 2
        };
        await using var pool = new ConnectionPool(
            connectionOptions: new ConnectionOptions
            {
                Proxy = useProxy ? new ProxyConfig("socks5h://proxy.example") : null
            });
        IConnectionPool transport = wrapPool ? new PoolWrapper(pool) : pool;
        await using var manager = new MetadataManager(transport, ["broker.internal:9092"], suppliedOptions);

        List<(string Host, int Port, IPAddress? Address)> endpoints =
            await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None);
        var effective = (MetadataOptions)typeof(MetadataManager)
            .GetField("_options", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        bool expectedProxyRouting = useProxy || suppliedProxyRouting;

        await Assert.That(lookup.InvocationCount).IsEqualTo(expectedProxyRouting ? 0 : 1);
        await Assert.That(endpoints.Count).IsEqualTo(1);
        await Assert.That(endpoints[0].Host).IsEqualTo("broker.internal");
        await Assert.That(endpoints[0].Port).IsEqualTo(9092);
        await Assert.That(endpoints[0].Address).IsNull();
        await Assert.That(effective.ResolveDnsThroughProxy).IsEqualTo(expectedProxyRouting);
        await Assert.That(effective.EnableBackgroundRefresh).IsFalse();
        await Assert.That(effective.InitTimeoutMs).IsEqualTo(1234);
        await Assert.That(effective.MaxInitRetries).IsEqualTo(2);
        await Assert.That(effective.DnsResolver).IsSameReferenceAs(suppliedOptions.DnsResolver);
        await Assert.That(ReferenceEquals(effective, suppliedOptions)).IsEqualTo(!useProxy || suppliedProxyRouting);
        await Assert.That(suppliedOptions.ResolveDnsThroughProxy).IsEqualTo(suppliedProxyRouting);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitializeAsync_ProxyDnsFailure_DoesNotRetryAsBootstrapDns(bool emptyAddresses)
    {
        var lookup = new FailingProxyDnsLookup(emptyAddresses);
        await using var pool = new ConnectionPool(
            clientId: "proxy-dns-test",
            connectionOptions: new ConnectionOptions
            {
                Proxy = new ProxyConfig("socks5h://missing-proxy.invalid:1080"),
                DnsResolver = new ClientDnsEndpointResolver(lookup)
            });
        await using var manager = new MetadataManager(
            new PoolWrapper(pool),
            ["broker.internal:9092"],
            new MetadataOptions
            {
                ResolveDnsThroughProxy = true,
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.None,
                BootstrapResolveTimeoutMs = 100,
                MaxInitRetries = 0
            });

        MetadataRefreshFailedException? exception = await Assert.That(() => manager.InitializeAsync().AsTask())
            .Throws<MetadataRefreshFailedException>();

        await Assert.That(exception!.InnerException).IsTypeOf<IOException>();
        await Assert.That(exception.InnerException!.Message).Contains("proxy 'missing-proxy.invalid:1080'");
        await Assert.That(exception.InnerException.InnerException).IsTypeOf<SocketException>();
        await Assert.That(lookup.InvocationCount).IsEqualTo(1);
        await Assert.That(lookup.LastHost).IsEqualTo("missing-proxy.invalid");
    }

    private sealed class FailingProxyDnsLookup(bool emptyAddresses) : IDnsLookup
    {
        public int InvocationCount
        {
            get; private set;
        }

        public string? LastHost
        {
            get; private set;
        }

        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            InvocationCount++;
            LastHost = host;
            return emptyAddresses
                ? ValueTask.FromResult<IPAddress[]>([])
                : ValueTask.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
        }

        public ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Canonical DNS was not requested.");
        }
    }

    internal sealed class PoolWrapper(IConnectionPool inner) : IConnectionPool, IConnectionPoolDnsRouting
    {
        public bool ResolveDnsThroughProxy => inner is IConnectionPoolDnsRouting { ResolveDnsThroughProxy: true };

        public ValueTask<IKafkaConnection> GetConnectionAsync(int brokerId, CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionAsync(brokerId, cancellationToken);
        }

        public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(int brokerId, int index, CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionByIndexAsync(brokerId, index, cancellationToken);
        }

        public ValueTask<IKafkaConnection> GetConnectionAsync(string host, int port, CancellationToken cancellationToken = default)
        {
            return inner.GetConnectionAsync(host, port, cancellationToken);
        }

        public void RegisterBroker(int brokerId, string host, int port)
        {
            inner.RegisterBroker(brokerId, host, port);
        }

        public ValueTask<int> ScaleConnectionGroupAsync(int brokerId, int newCount, CancellationToken cancellationToken = default)
        {
            return inner.ScaleConnectionGroupAsync(brokerId, newCount, cancellationToken);
        }

        public ValueTask<IKafkaConnection?> ShrinkConnectionGroupAsync(int brokerId, int newCount, CancellationToken cancellationToken = default)
        {
            return inner.ShrinkConnectionGroupAsync(brokerId, newCount, cancellationToken);
        }

        public ValueTask RemoveConnectionAsync(int brokerId)
        {
            return inner.RemoveConnectionAsync(brokerId);
        }

        public ValueTask CloseAllAsync()
        {
            return inner.CloseAllAsync();
        }

        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }
    }
}
