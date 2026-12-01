using System.Net;
using System.Net.Sockets;
using Dekaf.Metadata;
using Dekaf.Networking;

namespace Dekaf.Tests.Unit.Metadata;

public sealed class MetadataProxyTests
{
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

    internal sealed class PoolWrapper(IConnectionPool inner) : IConnectionPool
    {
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
