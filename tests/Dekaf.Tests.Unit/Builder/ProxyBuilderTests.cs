using System.Net;
using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dekaf.Tests.Unit.Builder;

[NotInParallel("AllProxyEnvironment")]
public sealed class ProxyBuilderTests
{
    [Test]
    public async Task FromEnvironment_ReadsAllProxyEnvironmentVariable()
    {
        using var environment = new ProxyEnvironment(upper: "socks5://user:pw@proxy.example:1081");

        var proxy = ProxyConfig.FromEnvironment();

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

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TypedRegistrations_PreserveProxyInConnectionOptions(bool useProxy)
    {
        ProxyConfig? proxy = useProxy
            ? new ProxyConfig("socks5h://proxy.example:1080") { Credentials = new NetworkCredential("user", "password") }
            : null;
        string[] servers = ["broker.internal:9092"];
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(new ProducerOptions { BootstrapServers = servers, Proxy = proxy });
            builder.AddConsumer<string, string>(new ConsumerOptions { BootstrapServers = servers, Proxy = proxy });
            builder.AddShareConsumer<string, string>(new ShareConsumerOptions
            {
                BootstrapServers = servers,
                GroupId = "share-group",
                Proxy = proxy
            });
            builder.AddAdminClient(new AdminClientOptions { BootstrapServers = servers, Proxy = proxy });
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        IKafkaShareConsumer<string, string> shareConsumer = provider.GetRequiredService<IKafkaShareConsumer<string, string>>();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();

        await Assert.That(GetPool(producer).EffectiveConnectionOptions.Proxy).IsEqualTo(proxy);
        await Assert.That(GetPool(consumer).EffectiveConnectionOptions.Proxy).IsEqualTo(proxy);
        await Assert.That(GetPool(shareConsumer).EffectiveConnectionOptions.Proxy).IsEqualTo(proxy);
        await Assert.That(GetPool(admin).EffectiveConnectionOptions.Proxy).IsEqualTo(proxy);
    }

    [Test]
    [Arguments(null)]
    [Arguments("socks5h://user:p%40ss@proxy.example:1081")]
    public async Task ConfigurationRegistrations_ApplyProxyToConnectionOptions(string? uri)
    {
        await using ServiceProvider provider = BuildConfiguredProvider(CreateConfiguration(uri));

        foreach (Type clientType in s_clientTypes)
        {
            ProxyConfig? proxy = GetPool(provider.GetRequiredService(clientType)).EffectiveConnectionOptions.Proxy;
            if (uri is null)
            {
                await Assert.That(proxy).IsNull();
                continue;
            }

            await Assert.That(proxy).IsNotNull();
            await Assert.That(proxy!.Host).IsEqualTo("proxy.example");
            await Assert.That(proxy.Port).IsEqualTo(1081);
            await Assert.That(proxy.Username).IsEqualTo("user");
            await Assert.That(proxy.Password).IsEqualTo("p@ss");
        }
    }

    [Test]
    public async Task ConfigurationRegistrations_FluentCallbackOverridesProxy()
    {
        var expected = new ProxyConfig("socks5h://override.example");
        await using ServiceProvider provider = BuildConfiguredProvider(
            CreateConfiguration("socks5h://configured.example"),
            expected);

        foreach (Type clientType in s_clientTypes)
        {
            await Assert.That(GetPool(provider.GetRequiredService(clientType)).EffectiveConnectionOptions.Proxy)
                .IsSameReferenceAs(expected);
        }
    }

    [Test]
    [Arguments("http://s3cr3t-user:s3cr3t-pw@proxy.example:3128")]
    [Arguments("s3cr3t-user:s3cr3t-pw@proxy.example:1080")]
    [Arguments("socks5h://s3cr3t-user:s3cr3t-pw@proxy.example:99999")]
    [Arguments("socks5h://s3cr3t-user:s3cr3t-pw@proxy.example:0")]
    [Arguments("")]
    public async Task ConfigurationRegistrations_InvalidProxy_ThrowNamingKeyWithoutCredentials(string uri)
    {
        await AssertEveryRegistrationRejectsProxyAsync(CreateConfiguration(uri));
    }

    [Test]
    public async Task ConfigurationRegistrations_NestedProxyObject_ThrowsInsteadOfConnectingDirectly()
    {
        IConfiguration configuration = CreateConfiguration("socks5h://proxy.example", "Proxy:Uri");

        await AssertEveryRegistrationRejectsProxyAsync(configuration);
    }

    [Test]
    public async Task ConfigurationRegistrations_NullProxy_ThrowsInsteadOfConnectingDirectly()
    {
        // The JSON provider loads both "Proxy": null and "Proxy": {} as a key with a null value.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kafka:BootstrapServers"] = "broker.internal:9092",
                ["Kafka:GroupId"] = "group",
                ["Kafka:proxy"] = null
            })
            .Build()
            .GetSection("Kafka");

        await AssertEveryRegistrationRejectsProxyAsync(configuration);
    }

    private static readonly Type[] s_clientTypes =
    [
        typeof(IKafkaProducer<string, string>),
        typeof(IKafkaConsumer<string, string>),
        typeof(IKafkaShareConsumer<string, string>),
        typeof(IAdminClient)
    ];

    private static async Task AssertEveryRegistrationRejectsProxyAsync(IConfiguration configuration)
    {
        Action<DekafBuilder>[] registrations =
        [
            builder => builder.AddProducer<string, string>(configuration),
            builder => builder.AddConsumer<string, string>(configuration),
            builder => builder.AddShareConsumer<string, string>(configuration),
            builder => builder.AddAdminClient(configuration)
        ];

        for (int i = 0; i < registrations.Length; i++)
        {
            Action<DekafBuilder> register = registrations[i];
            Type clientType = s_clientTypes[i];

            InvalidOperationException? exception = await Assert.That(async () =>
            {
                var services = new ServiceCollection();
                services.AddDekaf(register);
                await using ServiceProvider provider = services.BuildServiceProvider();
                provider.GetRequiredService(clientType);
            }).Throws<InvalidOperationException>();

            await Assert.That(exception!.Message).Contains("Kafka:Proxy");
            await Assert.That(exception.ToString()).DoesNotContain("s3cr3t");
        }
    }

    private static IConfiguration CreateConfiguration(string? proxy, string proxyKey = "Proxy")
    {
        var values = new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker.internal:9092",
            ["Kafka:GroupId"] = "group"
        };
        if (proxy is not null)
        {
            values[$"Kafka:{proxyKey}"] = proxy;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Kafka");
    }

    private static ServiceProvider BuildConfiguredProvider(IConfiguration configuration, ProxyConfig? fluentProxy = null)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            if (fluentProxy is null)
            {
                builder.AddProducer<string, string>(configuration);
                builder.AddConsumer<string, string>(configuration);
                builder.AddShareConsumer<string, string>(configuration);
                builder.AddAdminClient(configuration);
                return;
            }

            builder.AddProducer<string, string>(configuration, producer => producer.WithProxy(fluentProxy));
            builder.AddConsumer<string, string>(configuration, consumer => consumer.WithProxy(fluentProxy));
            builder.AddShareConsumer<string, string>(
                configuration,
                consumer => consumer.WithProxy(fluentProxy));
            builder.AddAdminClient(configuration, admin => admin.WithProxy(fluentProxy));
        });

        return services.BuildServiceProvider();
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
