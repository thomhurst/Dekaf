using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Builder;

[NotInParallel("AllProxyEnvironment")]
public sealed class Socks5ProxyBuilderTests
{
    [Test]
    public async Task WithSocks5Proxy_NoArguments_ReadsAllProxyEnvironmentVariable()
    {
        using var environment = new ProxyEnvironment(upper: "socks5://user:pw@proxy.example:1081");

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithSocks5Proxy()
            .Build();

        Socks5ProxyConfig? proxy = GetPool(producer).EffectiveConnectionOptions.Socks5Proxy;
        await Assert.That(proxy).IsNotNull();
        await Assert.That(proxy!.Host).IsEqualTo("proxy.example");
        await Assert.That(proxy.Port).IsEqualTo(1081);
        await Assert.That(proxy.Username).IsEqualTo("user");
        await Assert.That(proxy.Password).IsEqualTo("pw");
    }

    [Test]
    public async Task WithSocks5Proxy_NoArguments_PrefersLowercaseAllProxy()
    {
        using var environment = new ProxyEnvironment(
            lower: "socks5://lower.example:1080",
            upper: "socks5://upper.example:1080");

        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group")
            .WithSocks5Proxy()
            .Build();

        await Assert.That(GetPool(consumer).EffectiveConnectionOptions.Socks5Proxy!.Host)
            .IsEqualTo("lower.example");
    }

    [Test]
    public async Task WithSocks5Proxy_NoArguments_UnsetVariable_Throws()
    {
        using var environment = new ProxyEnvironment();

        await Assert.That(() => Kafka.CreateProducer<string, string>().WithSocks5Proxy())
            .Throws<InvalidOperationException>();
        await Assert.That(() => Kafka.CreateAdminClient().WithSocks5Proxy())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithSocks5Proxy_NoArguments_NonSocksVariable_Throws()
    {
        using var environment = new ProxyEnvironment(upper: "http://proxy.example:3128");

        InvalidOperationException? exception = await Assert.That(
                () => Kafka.CreateConsumer<string, string>().WithSocks5Proxy())
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message.Contains("ALL_PROXY", StringComparison.OrdinalIgnoreCase)).IsTrue();
    }

    [Test]
    public async Task WithSocks5Proxy_ExplicitConfig_IgnoresEnvironment()
    {
        using var environment = new ProxyEnvironment(upper: "socks5://env.example:1080");

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithSocks5Proxy(new Socks5ProxyConfig { Host = "explicit.example", Port = 9050 })
            .Build();

        Socks5ProxyConfig proxy = GetPool(producer).EffectiveConnectionOptions.Socks5Proxy!;
        await Assert.That(proxy.Host).IsEqualTo("explicit.example");
        await Assert.That(proxy.Port).IsEqualTo(9050);
    }

    [Test]
    public async Task Builders_WithoutSocks5Proxy_DoNotReadEnvironment()
    {
        using var environment = new ProxyEnvironment(upper: "socks5://env.example:1080");

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(GetPool(producer).EffectiveConnectionOptions.Socks5Proxy).IsNull();
    }

    [Test]
    public async Task RootClient_WithSocks5Proxy_ConfiguresSharedConnectionPool()
    {
        using var environment = new ProxyEnvironment(upper: "socks5://shared.example:1080");

        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder.WithSocks5Proxy());
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        await Assert.That(GetPool(producer).EffectiveConnectionOptions.Socks5Proxy!.Host)
            .IsEqualTo("shared.example");
        await Assert.That(() => client.CreateProducer<string, string>().WithSocks5Proxy())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task AdminClient_WithSocks5Proxy_PropagatesToConnectionPool()
    {
        var config = new Socks5ProxyConfig { Host = "proxy.example" };

        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092")
            .WithSocks5Proxy(config)
            .Build();

        await Assert.That(GetPool(admin).EffectiveConnectionOptions.Socks5Proxy).IsSameReferenceAs(config);
    }

    private static ConnectionPool GetPool(object client)
    {
        for (Type? type = client.GetType(); type is not null; type = type.BaseType)
        {
            FieldInfo? field = type.GetField("_connectionPool", BindingFlags.NonPublic | BindingFlags.Instance);
            if (field?.GetValue(client) is ConnectionPool pool)
            {
                return pool;
            }
        }

        throw new InvalidOperationException($"No ConnectionPool on {client.GetType()}");
    }

    /// <summary>
    /// Sets both spellings for the test and restores them afterwards. On Windows environment
    /// variable names are case-insensitive, so the two spellings share one slot there.
    /// </summary>
    private sealed class ProxyEnvironment : IDisposable
    {
        private readonly string? _lower = Environment.GetEnvironmentVariable("all_proxy");
        private readonly string? _upper = Environment.GetEnvironmentVariable("ALL_PROXY");

        public ProxyEnvironment(string? lower = null, string? upper = null)
        {
            Environment.SetEnvironmentVariable("all_proxy", null);
            Environment.SetEnvironmentVariable("ALL_PROXY", null);
            Environment.SetEnvironmentVariable("ALL_PROXY", upper);
            if (lower is not null)
            {
                Environment.SetEnvironmentVariable("all_proxy", lower);
            }
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("all_proxy", null);
            Environment.SetEnvironmentVariable("ALL_PROXY", null);
            Environment.SetEnvironmentVariable("ALL_PROXY", _upper);
            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("all_proxy", _lower);
            }
        }
    }
}
