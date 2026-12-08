using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dekaf.Tests.Unit.Extensions;

public sealed class MetadataSettingsRegistrationTests
{
    private const string BootstrapServer = "localhost:9092";

    public enum ClientKind
    {
        Producer,
        Consumer,
        ShareConsumer,
        Admin
    }

    [Test]
    [MatrixDataSource]
    public async Task MetadataMaxAgeMs_ReachesMetadataManager(
        [Matrix(ClientKind.Producer, ClientKind.Consumer, ClientKind.ShareConsumer, ClientKind.Admin)] ClientKind kind,
        [Matrix(true, false)] bool useTypedOptions,
        [Matrix(1L, 60_000L, 4_294_967_294L)] long metadataMaxAgeMs)
    {
        await using ServiceProvider provider = Register(kind, useTypedOptions, metadataMaxAgeMs);

        MetadataOptions options = GetMetadataOptions(Resolve(provider, kind));

        await Assert.That(options.MetadataRefreshInterval).IsEqualTo(TimeSpan.FromMilliseconds(metadataMaxAgeMs));
    }

    [Test]
    [MatrixDataSource]
    public async Task MetadataMaxAgeMs_OutOfRange_ThrowsNamingTheSetting(
        [Matrix(ClientKind.Producer, ClientKind.Consumer, ClientKind.ShareConsumer, ClientKind.Admin)] ClientKind kind,
        [Matrix(true, false)] bool useTypedOptions,
        [Matrix(-1L, 0L, 4_294_967_295L, long.MaxValue)] long metadataMaxAgeMs)
    {
        // Some registrations apply the settings immediately and others when the client is resolved.
        await Assert.That(async () =>
        {
            await using ServiceProvider provider = Register(kind, useTypedOptions, metadataMaxAgeMs);
            Resolve(provider, kind);
        }).Throws<ArgumentOutOfRangeException>().WithParameterName("MetadataMaxAgeMs");
    }

    [Test]
    [MatrixDataSource]
    public async Task WithMetadataMaxAge_InCallback_OverridesConfiguration(
        [Matrix(ClientKind.Producer, ClientKind.Consumer, ClientKind.ShareConsumer, ClientKind.Admin)] ClientKind kind)
    {
        IConfiguration configuration = Configuration(("MetadataMaxAgeMs", "60000"));
        var interval = TimeSpan.FromSeconds(7);
        var services = new ServiceCollection();
        services.AddDekaf(builder => _ = kind switch
        {
            ClientKind.Producer => builder.AddProducer<string, string>(configuration, x => x.WithMetadataMaxAge(interval)),
            ClientKind.Consumer => builder.AddConsumer<string, string>(configuration, x => x.WithMetadataMaxAge(interval)),
            ClientKind.ShareConsumer => builder.AddShareConsumer<string, string>(configuration, x => x.WithMetadataMaxAge(interval)),
            _ => builder.AddAdminClient(configuration, x => x.WithMetadataMaxAge(interval))
        });
        await using ServiceProvider provider = services.BuildServiceProvider();

        MetadataOptions options = GetMetadataOptions(Resolve(provider, kind));

        await Assert.That(options.MetadataRefreshInterval).IsEqualTo(interval);
    }

    [Test]
    public async Task MetadataMaxAgeMs_DefaultsToFifteenMinutes()
    {
        await Assert.That(new ProducerOptions { BootstrapServers = [BootstrapServer] }.MetadataMaxAgeMs).IsEqualTo(900_000);
        await Assert.That(new ConsumerOptions { BootstrapServers = [BootstrapServer] }.MetadataMaxAgeMs).IsEqualTo(900_000);
        await Assert.That(new AdminClientOptions { BootstrapServers = [BootstrapServer] }.MetadataMaxAgeMs).IsEqualTo(900_000);
        await Assert.That(new ShareConsumerOptions { BootstrapServers = [BootstrapServer], GroupId = "group" }.MetadataMaxAgeMs)
            .IsEqualTo(900_000);
    }

    [Test]
    public async Task ClientConstructors_WithoutMetadataOptions_UseMetadataMaxAgeMs()
    {
        await using var producer = new KafkaProducer<string, string>(
            new ProducerOptions { BootstrapServers = [BootstrapServer], MetadataMaxAgeMs = 60_000 },
            Serializers.String,
            Serializers.String);
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions { BootstrapServers = [BootstrapServer], MetadataMaxAgeMs = 60_000 },
            Serializers.String,
            Serializers.String);
        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = [BootstrapServer], MetadataMaxAgeMs = 60_000 });

        foreach (object client in new object[] { producer, consumer, admin })
        {
            await Assert.That(GetMetadataOptions(client).MetadataRefreshInterval).IsEqualTo(TimeSpan.FromMinutes(1));
        }
    }

    [Test]
    public async Task ShareConsumer_Defaults_MatchConsumer()
    {
        await using IKafkaShareConsumer<string, string> share = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(BootstrapServer)
            .WithGroupId("group")
            .Build();

        MetadataOptions options = GetMetadataOptions(share);

        await Assert.That(options.MetadataRefreshInterval).IsEqualTo(TimeSpan.FromMinutes(15));
        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.Rebootstrap);
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(300_000);
    }

    [Test]
    public async Task ShareConsumer_BuilderValues_ReachMetadataManager()
    {
        await using IKafkaShareConsumer<string, string> share = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(BootstrapServer)
            .WithGroupId("group")
            .WithMetadataMaxAge(TimeSpan.FromMinutes(2))
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None)
            .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromSeconds(30))
            .Build();

        MetadataOptions options = GetMetadataOptions(share);

        await Assert.That(options.MetadataRefreshInterval).IsEqualTo(TimeSpan.FromMinutes(2));
        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(30_000);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShareConsumer_RecoverySettings_AreBound(bool useTypedOptions)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => _ = useTypedOptions
            ? builder.AddShareConsumer<string, string>(new ShareConsumerOptions
            {
                BootstrapServers = [BootstrapServer],
                GroupId = "group",
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.None,
                MetadataRecoveryRebootstrapTriggerMs = 30_000
            })
            : builder.AddShareConsumer<string, string>(Configuration(
                ("MetadataRecoveryStrategy", "None"),
                ("MetadataRecoveryRebootstrapTriggerMs", "30000"))));
        await using ServiceProvider provider = services.BuildServiceProvider();

        MetadataOptions options = GetMetadataOptions(Resolve(provider, ClientKind.ShareConsumer));

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(30_000);
    }

    [Test]
    public async Task ShareConsumer_NegativeRebootstrapTrigger_Throws()
    {
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>()
                .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(-1)))
            .Throws<ArgumentOutOfRangeException>()
            .WithParameterName("trigger");
    }

    [Test]
    public async Task ShareConsumer_FromSharedClient_RejectsMetadataSettings()
    {
        await using KafkaClient client = Kafka.Connect(BootstrapServer);

        await Assert.That(() => client.CreateShareConsumer<string, string>("group").WithMetadataMaxAge(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>("group")
                .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>("group")
                .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
    }

    private static ServiceProvider Register(ClientKind kind, bool useTypedOptions, long metadataMaxAgeMs)
    {
        IConfiguration configuration = Configuration(
            ("MetadataMaxAgeMs", metadataMaxAgeMs.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var services = new ServiceCollection();
        services.AddDekaf(builder => _ = (kind, useTypedOptions) switch
        {
            (ClientKind.Producer, true) => builder.AddProducer<string, string>(
                new ProducerOptions { BootstrapServers = [BootstrapServer], MetadataMaxAgeMs = metadataMaxAgeMs }),
            (ClientKind.Producer, false) => builder.AddProducer<string, string>(configuration),
            (ClientKind.Consumer, true) => builder.AddConsumer<string, string>(
                new ConsumerOptions { BootstrapServers = [BootstrapServer], GroupId = "group", MetadataMaxAgeMs = metadataMaxAgeMs }),
            (ClientKind.Consumer, false) => builder.AddConsumer<string, string>(configuration),
            (ClientKind.ShareConsumer, true) => builder.AddShareConsumer<string, string>(
                new ShareConsumerOptions { BootstrapServers = [BootstrapServer], GroupId = "group", MetadataMaxAgeMs = metadataMaxAgeMs }),
            (ClientKind.ShareConsumer, false) => builder.AddShareConsumer<string, string>(configuration),
            (_, true) => builder.AddAdminClient(
                new AdminClientOptions { BootstrapServers = [BootstrapServer], MetadataMaxAgeMs = metadataMaxAgeMs }),
            (_, false) => builder.AddAdminClient(configuration)
        });
        return services.BuildServiceProvider();
    }

    private static object Resolve(IServiceProvider provider, ClientKind kind)
    {
        return kind switch
        {
            ClientKind.Producer => provider.GetRequiredService<IKafkaProducer<string, string>>(),
            ClientKind.Consumer => provider.GetRequiredService<IKafkaConsumer<string, string>>(),
            ClientKind.ShareConsumer => provider.GetRequiredService<IKafkaShareConsumer<string, string>>(),
            _ => provider.GetRequiredService<IAdminClient>()
        };
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["BootstrapServers"] = BootstrapServer,
            ["GroupId"] = "group"
        };
        foreach ((string key, string value) in settings)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static MetadataOptions GetMetadataOptions(object client)
    {
        var manager = (MetadataManager)client.GetType()
            .GetField("_metadataManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(client)!;
        return manager.Options;
    }
}
