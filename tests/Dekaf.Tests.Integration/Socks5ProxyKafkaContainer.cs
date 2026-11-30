using Dekaf.Networking;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using TUnit.Core.Interfaces;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Kafka reachable only through a SOCKS5 proxy, shared across the test session. The broker
/// publishes no host port and advertises a Docker network alias the host cannot resolve, so a
/// client connects only when it tunnels through the proxy and lets the proxy resolve the name.
/// </summary>
public sealed class Socks5ProxyKafkaContainer : IAsyncInitializer, IAsyncDisposable
{
    internal const string ProxyImage =
        "serjs/go-socks5-proxy:v0.0.4@sha256:6828ddb2a6a93dec85209b69cd3842bd80094f7dd52f35ee1dd0f9e9165e2188";

    public const string KafkaAlias = "socks5-kafka";
    public const string ProxyUsername = "dekaf";
    public const string ProxyPassword = "dekaf-secret";

    private const ushort KafkaClientPort = 9092;
    private const ushort KafkaControllerPort = 9093;
    private const ushort ProxyPort = 1080;

    private INetwork? _network;
    private IContainer? _kafka;
    private IContainer? _proxy;

    public const string BootstrapServers = "socks5-kafka:9092";

    public string ProxyHost
    {
        get; private set;
    } = string.Empty;

    public int ProxyMappedPort
    {
        get; private set;
    }

    public Socks5ProxyConfig CreateProxyConfig(string password = ProxyPassword)
    {
        return new Socks5ProxyConfig
        {
            Host = ProxyHost,
            Port = ProxyMappedPort,
            Username = ProxyUsername,
            Password = password
        };
    }

    public async Task InitializeAsync()
    {
        await ContainerStartupRetry.RunAsync(
            StartAttemptAsync,
            DisposeAttemptAsync,
            ContainerStartupRetry.IsKnownTransient).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeAttemptAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private async Task StartAttemptAsync()
    {
        _network = new NetworkBuilder()
            .WithName($"socks5-kafka-network-{Guid.NewGuid():N}")
            .Build();
        await _network.CreateAsync().ConfigureAwait(false);

        _kafka = new ContainerBuilder($"apache/kafka:{KafkaContainerDefault.ImageTag}")
            .WithNetwork(_network)
            .WithNetworkAliases(KafkaAlias)
            .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms512m")
            .WithEnvironment("KAFKA_NODE_ID", "1")
            .WithEnvironment("KAFKA_PROCESS_ROLES", "broker,controller")
            .WithEnvironment(
                "KAFKA_LISTENERS",
                $"CLIENT://0.0.0.0:{KafkaClientPort},CONTROLLER://0.0.0.0:{KafkaControllerPort}")
            .WithEnvironment("KAFKA_ADVERTISED_LISTENERS", $"CLIENT://{KafkaAlias}:{KafkaClientPort}")
            .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "CLIENT:PLAINTEXT,CONTROLLER:PLAINTEXT")
            .WithEnvironment("KAFKA_INTER_BROKER_LISTENER_NAME", "CLIENT")
            .WithEnvironment("KAFKA_CONTROLLER_LISTENER_NAMES", "CONTROLLER")
            .WithEnvironment("KAFKA_CONTROLLER_QUORUM_VOTERS", $"1@localhost:{KafkaControllerPort}")
            .WithEnvironment("KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_OFFSETS_TOPIC_NUM_PARTITIONS", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_MIN_ISR", "1")
            .WithEnvironment("KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS", "0")
            .WithEnvironment("CLUSTER_ID", "Xk2pYtZ7RlqvCj0f9wSo5A")
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged(".*Transitioning from RECOVERY to RUNNING.*"))
            .Build();
        await _kafka.StartAsync().ConfigureAwait(false);

        _proxy = new ContainerBuilder(ProxyImage)
            .WithNetwork(_network)
            .WithPortBinding(ProxyPort, true)
            .WithEnvironment("PROXY_USER", ProxyUsername)
            .WithEnvironment("PROXY_PASSWORD", ProxyPassword)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged(".*Start listening proxy service.*"))
            .Build();
        await _proxy.StartAsync().ConfigureAwait(false);

        // Hostname honours TESTCONTAINERS_HOST_OVERRIDE and remote Docker hosts.
        ProxyHost = _proxy.Hostname;
        ProxyMappedPort = _proxy.GetMappedPublicPort(ProxyPort);
    }

    private async ValueTask DisposeAttemptAsync()
    {
        if (_proxy is not null)
        {
            await _proxy.DisposeAsync().ConfigureAwait(false);
            _proxy = null;
        }

        if (_kafka is not null)
        {
            await _kafka.DisposeAsync().ConfigureAwait(false);
            _kafka = null;
        }

        if (_network is not null)
        {
            await _network.DisposeAsync().ConfigureAwait(false);
            _network = null;
        }
    }
}
