using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Producer;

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
        Socks5ProxyConfig proxy = kafka.CreateProxyConfig();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(Socks5ProxyKafkaContainer.BootstrapServers)
            .WithSocks5Proxy(proxy)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        RecordMetadata first = await producer.ProduceAsync(topic, "key-0", "value-0", timeout.Token);
        RecordMetadata second = await producer.ProduceAsync(topic, "key-1", "value-1", timeout.Token);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(Socks5ProxyKafkaContainer.BootstrapServers)
            .WithSocks5Proxy(proxy)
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
        await Assert.That(values).IsEquivalentTo(["value-0", "value-1"]);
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
                .WithSocks5Proxy()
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
    public async Task Producer_WrongProxyPassword_FailsBootstrapWithAuthenticationException()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Assert.That(async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(Socks5ProxyKafkaContainer.BootstrapServers)
                .WithSocks5Proxy(kafka.CreateProxyConfig(password: "wrong-password"))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync(timeout.Token);
        }).Throws<AuthenticationException>();
    }
}
