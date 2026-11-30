using System.Net;
using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Builder;

[NotInParallel("AllProxyEnvironment")]
public sealed class ProxyBuilderTests
{
    [Test]
    public async Task FromEnvironment_ReadsAllProxyEnvironmentVariable()
    {
        using var environment = new ProxyEnvironment(upper: "socks5://user:pw@proxy.example:1081");

        ProxyConfig proxy = ProxyConfig.FromEnvironment();

        await Assert.That(proxy.Uri).IsEqualTo(new Uri("socks5://user:pw@proxy.example:1081"));
        await Assert.That(proxy.Host).IsEqualTo("proxy.example");
        await Assert.That(proxy.Port).IsEqualTo(1081);
        await Assert.That(proxy.Username).IsEqualTo("user");
        await Assert.That(proxy.Password).IsEqualTo("pw");
    }

    [Test]
    public async Task FromEnvironment_PrefersLowercaseAllProxy()
    {
        using var environment = new ProxyEnvironment(
            lower: "socks5h://lower.example:1080",
            upper: "socks5h://upper.example:1080");

        await Assert.That(ProxyConfig.FromEnvironment().Host).IsEqualTo("lower.example");
    }

    [Test]
    public async Task FromEnvironment_UnsetVariable_Throws()
    {
        using var environment = new ProxyEnvironment();

        await Assert.That(() => ProxyConfig.FromEnvironment()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task FromEnvironment_UnsupportedScheme_ThrowsNamingVariable()
    {
        using var environment = new ProxyEnvironment(upper: "http://proxy.example:3128");

        InvalidOperationException? exception = await Assert.That(() => ProxyConfig.FromEnvironment())
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message.Contains("ALL_PROXY", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(exception.InnerException).IsTypeOf<ArgumentException>();
    }

    [Test]
    public async Task WithProxy_FromEnvironment_ConfiguresConnectionPool()
    {
        using var environment = new ProxyEnvironment(upper: "socks5h://env.example:1080");

        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group")
            .WithProxy(ProxyConfig.FromEnvironment())
            .Build();

        await Assert.That(GetPool(consumer).EffectiveConnectionOptions.Proxy!.Host).IsEqualTo("env.example");
    }

    [Test]
    public async Task WithProxy_ExplicitCredentials_OverrideUriUserInfo()
    {
        var config = new ProxyConfig("socks5h://uri-user:uri-pw@proxy.example:9050")
        {
            Credentials = new NetworkCredential("explicit-user", "explicit-pw")
        };

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithProxy(config)
            .Build();

        ProxyConfig proxy = GetPool(producer).EffectiveConnectionOptions.Proxy!;
        await Assert.That(proxy).IsSameReferenceAs(config);
        await Assert.That(proxy.Port).IsEqualTo(9050);
        await Assert.That(proxy.Username).IsEqualTo("explicit-user");
        await Assert.That(proxy.Password).IsEqualTo("explicit-pw");
    }

    [Test]
    public async Task Builders_WithoutProxy_DoNotReadEnvironment()
    {
        using var environment = new ProxyEnvironment(upper: "socks5://env.example:1080");

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(GetPool(producer).EffectiveConnectionOptions.Proxy).IsNull();
    }

    [Test]
    public async Task RootClient_WithProxy_ConfiguresSharedConnectionPool()
    {
        var config = new ProxyConfig("socks5h://shared.example");

        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder.WithProxy(config));
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        await Assert.That(GetPool(producer).EffectiveConnectionOptions.Proxy).IsSameReferenceAs(config);
        await Assert.That(() => client.CreateProducer<string, string>().WithProxy(config))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task AdminClient_WithProxy_PropagatesToConnectionPool()
    {
        var config = new ProxyConfig("socks5h://proxy.example");

        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092")
            .WithProxy(config)
            .Build();

        await Assert.That(GetPool(admin).EffectiveConnectionOptions.Proxy).IsSameReferenceAs(config);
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
