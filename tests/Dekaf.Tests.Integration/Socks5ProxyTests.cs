using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Networking;
using Dekaf.Producer;
using Microsoft.Extensions.DependencyInjection;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Clients reach a broker that is only reachable through a real SOCKS5 proxy. The broker
/// advertises a Docker network alias, so these pass only if every connection, including the
/// ones to advertised addresses from metadata, tunnels through the proxy with remote DNS.
/// </summary>
[Category("NetworkPartition")]
[NotInParallel("Socks5ProxyKafkaContainer")]
[ClassDataSource<Socks5ProxyKafkaContainer>(Shared = SharedType.PerTestSession)]
public class Socks5ProxyTests(Socks5ProxyKafkaContainer kafka)
{
    [Test]
    public async Task ProduceAndConsume_ThroughAuthenticatedProxy_RoundTripsRecords()
    {
        string topic = $"socks5-{Guid.NewGuid():N}";
        ProxyConfig proxy = kafka.CreateProxyConfig();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(Socks5ProxyKafkaContainer.BootstrapServers)
            .WithProxy(proxy)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        RecordMetadata first = await producer.ProduceAsync(topic, "key-0", "value-0", timeout.Token);
        RecordMetadata second = await producer.ProduceAsync(topic, "key-1", "value-1", timeout.Token);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(Socks5ProxyKafkaContainer.BootstrapServers)
            .WithProxy(proxy)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(new TopicPartition(topic, 0));

        var values = new List<string>();
        await foreach (ConsumeResult<string, string> message in consumer.ConsumeAsync(timeout.Token))
        {
            values.Add(message.Value!);
            if (values.Count == 2)
            {
                break;
            }
        }

        await Assert.That(first.Offset).IsEqualTo(0);
        await Assert.That(second.Offset).IsEqualTo(1);
        await Assert.That(values).IsEquivalentTo(["value-0", "value-1"], StringComparer.Ordinal);
    }

    [Test]
    public async Task AdminClient_TypedRegistration_DescribesClusterThroughAuthenticatedProxy()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddAdminClient(new AdminClientOptions
        {
            BootstrapServers = [Socks5ProxyKafkaContainer.BootstrapServers],
            Proxy = kafka.CreateProxyConfig()
        }));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ClusterDescription cluster = await admin.DescribeClusterAsync(timeout.Token);

        await Assert.That(cluster.Nodes).Count().IsEqualTo(1);
        await Assert.That(cluster.Nodes[0].Host).IsEqualTo(Socks5ProxyKafkaContainer.KafkaAlias);
    }

    [Test]
    [NotInParallel("AllProxyEnvironment")]
    public async Task AdminClient_ProxyFromAllProxyEnvironment_DescribesCluster()
    {
        string? previousLower = Environment.GetEnvironmentVariable("all_proxy");
        string? previousUpper = Environment.GetEnvironmentVariable("ALL_PROXY");
        try
        {
            Environment.SetEnvironmentVariable("all_proxy", null);
            Environment.SetEnvironmentVariable(
                "ALL_PROXY",
                $"socks5h://{Socks5ProxyKafkaContainer.ProxyUsername}:{Socks5ProxyKafkaContainer.ProxyPassword}" +
                $"@{kafka.ProxyHost}:{kafka.ProxyMappedPort}");

            await using IAdminClient admin = Kafka.CreateAdminClient()
                .WithBootstrapServers(Socks5ProxyKafkaContainer.BootstrapServers)
                .WithProxy(ProxyConfig.FromEnvironment())
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .Build();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            ClusterDescription cluster = await admin.DescribeClusterAsync(timeout.Token);

            await Assert.That(cluster.Nodes).Count().IsEqualTo(1);
            await Assert.That(cluster.Nodes[0].Host).IsEqualTo(Socks5ProxyKafkaContainer.KafkaAlias);
        }
        finally
        {
            Environment.SetEnvironmentVariable("all_proxy", previousLower);
            Environment.SetEnvironmentVariable("ALL_PROXY", previousUpper);
        }
    }

    [Test]
    public async Task ProduceAndConsume_TlsThroughProxy_ValidatesBrokerHostname()
    {
        // The broker certificate's only name is the broker alias, never the proxy host, so this
        // passes only if TLS runs end to end inside the tunnel and validates the broker name.
        string topic = $"socks5-tls-{Guid.NewGuid():N}";
        ProxyConfig proxy = kafka.CreateProxyConfig();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(Socks5ProxyKafkaContainer.TlsBootstrapServers)
            .WithProxy(proxy)
            .UseTls(kafka.CreateTlsConfig())
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(timeout.Token);

        RecordMetadata produced = await producer.ProduceAsync(topic, "key", "tls-value", timeout.Token);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(Socks5ProxyKafkaContainer.TlsBootstrapServers)
            .WithProxy(proxy)
            .UseTls(kafka.CreateTlsConfig())
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(timeout.Token);
        consumer.Assign(new TopicPartition(topic, 0));

        string? consumed = null;
        await foreach (ConsumeResult<string, string> message in consumer.ConsumeAsync(timeout.Token))
        {
            consumed = message.Value;
            break;
        }

        await Assert.That(produced.Offset).IsEqualTo(0);
        await Assert.That(consumed).IsEqualTo("tls-value");
    }

    [Test]
    public async Task Producer_TlsTargetHostIsProxyHost_FailsCertificateValidation()
    {
        // Control for the test above: validating against the proxy's name must fail, which shows
        // the broker certificate is really checked and TlsConfig.TargetHost still takes precedence.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(Socks5ProxyKafkaContainer.TlsBootstrapServers)
                .WithProxy(kafka.CreateProxyConfig())
                .UseTls(kafka.CreateTlsConfig(targetHost: kafka.ProxyHost))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync(timeout.Token);
        });

        await Assert.That(exception!.ToString()).Contains("RemoteCertificateNameMismatch");
    }

    [Test]
    public async Task Producer_WrongProxyPassword_FailsBootstrapWithAuthenticationException()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Assert.That(async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(Socks5ProxyKafkaContainer.BootstrapServers)
                .WithProxy(kafka.CreateProxyConfig(password: "wrong-password"))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync(timeout.Token);
        }).Throws<AuthenticationException>();
    }
}
