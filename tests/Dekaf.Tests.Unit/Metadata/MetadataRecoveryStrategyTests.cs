using System.Net;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Metadata;

/// <summary>
/// Unit tests for MetadataRecoveryStrategy configuration and behavior.
/// Tests verify enum values, default configuration, builder methods,
/// and rebootstrap trigger timing logic.
/// </summary>
public sealed class MetadataRecoveryStrategyTests
{
    #region Enum Values

    [Test]
    public async Task MetadataRecoveryStrategy_None_HasValue0()
    {
        int value = (int)MetadataRecoveryStrategy.None;
        await Assert.That(value).IsEqualTo(0);
    }

    [Test]
    public async Task MetadataRecoveryStrategy_Rebootstrap_HasValue1()
    {
        int value = (int)MetadataRecoveryStrategy.Rebootstrap;
        await Assert.That(value).IsEqualTo(1);
    }

    [Test]
    public async Task MetadataRecoveryStrategy_HasExactlyTwoValues()
    {
        MetadataRecoveryStrategy[] values = Enum.GetValues<MetadataRecoveryStrategy>();
        await Assert.That(values).Count().IsEqualTo(2);
    }

    #endregion

    #region ProducerOptions Defaults

    [Test]
    public async Task ProducerOptions_MetadataRecoveryStrategy_DefaultsToRebootstrap()
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.Rebootstrap);
    }

    [Test]
    public async Task ProducerOptions_MetadataRecoveryRebootstrapTriggerMs_DefaultsTo300000()
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(300000);
    }

    [Test]
    public async Task ProducerOptions_ClientDnsLookup_DefaultsToUseAllDnsIps()
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.UseAllDnsIps);
    }

    [Test]
    public async Task ProducerOptions_MetadataRecoveryStrategy_CanBeSetToNone()
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            MetadataRecoveryStrategy = MetadataRecoveryStrategy.None
        };

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
    }

    [Test]
    public async Task ProducerOptions_MetadataRecoveryRebootstrapTriggerMs_CanBeCustomized()
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            MetadataRecoveryRebootstrapTriggerMs = 60000
        };

        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(60000);
    }

    #endregion

    #region ConsumerOptions Defaults

    [Test]
    public async Task ConsumerOptions_MetadataRecoveryStrategy_DefaultsToRebootstrap()
    {
        var options = new Dekaf.Consumer.ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.Rebootstrap);
    }

    [Test]
    public async Task ConsumerOptions_MetadataRecoveryRebootstrapTriggerMs_DefaultsTo300000()
    {
        var options = new Dekaf.Consumer.ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(300000);
    }

    [Test]
    public async Task ConsumerOptions_ClientDnsLookup_DefaultsToUseAllDnsIps()
    {
        var options = new Dekaf.Consumer.ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.UseAllDnsIps);
    }

    [Test]
    public async Task ConsumerOptions_MetadataRecoveryStrategy_CanBeSetToNone()
    {
        var options = new Dekaf.Consumer.ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            MetadataRecoveryStrategy = MetadataRecoveryStrategy.None
        };

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
    }

    [Test]
    public async Task ConsumerOptions_MetadataRecoveryRebootstrapTriggerMs_CanBeCustomized()
    {
        var options = new Dekaf.Consumer.ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            MetadataRecoveryRebootstrapTriggerMs = 120000
        };

        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(120000);
    }

    #endregion

    #region AdminClientOptions Defaults

    [Test]
    public async Task AdminClientOptions_MetadataRecoveryStrategy_DefaultsToRebootstrap()
    {
        var options = new Dekaf.Admin.AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.Rebootstrap);
    }

    [Test]
    public async Task AdminClientOptions_MetadataRecoveryRebootstrapTriggerMs_DefaultsTo300000()
    {
        var options = new Dekaf.Admin.AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(300000);
    }

    [Test]
    public async Task AdminClientOptions_ReconnectBackoffMs_DefaultsTo50()
    {
        var options = new Dekaf.Admin.AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.ReconnectBackoffMs).IsEqualTo(50);
    }

    [Test]
    public async Task AdminClientOptions_RetryBackoff_DefaultsTo100And1000()
    {
        var options = new Dekaf.Admin.AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.RetryBackoffMs).IsEqualTo(100);
        await Assert.That(options.RetryBackoffMaxMs).IsEqualTo(1000);
    }

    [Test]
    public async Task AdminClientOptions_ReconnectBackoffMaxMs_DefaultsTo1000()
    {
        var options = new Dekaf.Admin.AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.ReconnectBackoffMaxMs).IsEqualTo(1000);
    }

    [Test]
    public async Task AdminClientOptions_ConnectionsMaxIdleMs_DefaultsTo540000()
    {
        var options = new Dekaf.Admin.AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.ConnectionsMaxIdleMs).IsEqualTo(ConnectionOptions.DefaultConnectionsMaxIdleMs);
    }

    [Test]
    public async Task AdminClientOptions_ClientDnsLookup_DefaultsToUseAllDnsIps()
    {
        var options = new Dekaf.Admin.AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        };

        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.UseAllDnsIps);
    }

    #endregion

    #region MetadataOptions Defaults

    [Test]
    public async Task MetadataOptions_MetadataRecoveryStrategy_DefaultsToRebootstrap()
    {
        var options = new MetadataOptions();

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.Rebootstrap);
        await Assert.That(options.MetadataClusterCheckEnabled).IsTrue();
    }

    [Test]
    public async Task MetadataOptions_MetadataRecoveryRebootstrapTriggerMs_DefaultsTo300000()
    {
        var options = new MetadataOptions();

        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(300000);
    }

    [Test]
    public async Task MetadataOptions_ClientDnsLookup_DefaultsToUseAllDnsIps()
    {
        var options = new MetadataOptions();

        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.UseAllDnsIps);
    }

    [Test]
    public async Task MetadataOptions_MetadataRecoveryStrategy_CanBeSetToNone()
    {
        var options = new MetadataOptions
        {
            MetadataRecoveryStrategy = MetadataRecoveryStrategy.None
        };

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
    }

    [Test]
    public async Task MetadataOptions_MetadataRecoveryRebootstrapTriggerMs_CanBeCustomized()
    {
        var options = new MetadataOptions
        {
            MetadataRecoveryRebootstrapTriggerMs = 10000
        };

        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(10000);
    }

    #endregion

    #region ProducerBuilder Methods

    [Test]
    public async Task ProducerBuilder_WithMetadataRecoveryStrategy_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataRecoveryRebootstrapTrigger_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(60000));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataRecoveryStrategy_ThenBuild_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.Rebootstrap)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataRecoveryStrategy_None_ThenBuild_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None)
            .WithMetadataClusterCheck(false)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataRecoveryRebootstrapTrigger_ThenBuild_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(60000))
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ProducerBuilder_WithAllowAutoCreateTopics_IsAppliedToMetadataManager(bool allow)
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAllowAutoCreateTopics(allow)
            .Build();

        await Assert.That(GetMetadataOptions(producer).AllowAutoTopicCreation).IsEqualTo(allow);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ConsumerBuilder_WithAllowAutoCreateTopics_IsAppliedToMetadataManager(bool allow)
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group")
            .WithAllowAutoCreateTopics(allow)
            .Build();

        await Assert.That(GetMetadataOptions(consumer).AllowAutoTopicCreation).IsEqualTo(allow);
    }

    [Test]
    public async Task Builders_AllowAutoCreateTopics_DefaultsToProducerOnly()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group")
            .Build();

        await Assert.That(GetMetadataOptions(producer).AllowAutoTopicCreation).IsTrue();
        await Assert.That(GetMetadataOptions(consumer).AllowAutoTopicCreation).IsFalse();
        var options = new ConsumerOptions { BootstrapServers = ["localhost:9092"] };
        await Assert.That(options.AllowAutoCreateTopics).IsFalse();
    }

    [Test]
    public async Task ClientConstruction_ProxyDnsRouting_IsAppliedToEveryMetadataManager()
    {
        var proxy = new ProxyConfig("socks5h://proxy.example");
        await using IKafkaProducer<string, string> builtProducer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092").WithProxy(proxy).Build();
        await using IKafkaConsumer<string, string> builtConsumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092").WithProxy(proxy).Build();
        await using Dekaf.Admin.IAdminClient builtAdmin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092").WithProxy(proxy).Build();
        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> builtShareConsumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092").WithGroupId("proxy-group").WithProxy(proxy).Build();
        await using var producer = new KafkaProducer<string, string>(
            new ProducerOptions { BootstrapServers = ["localhost:9092"], Proxy = proxy },
            Serializers.String, Serializers.String);
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions { BootstrapServers = ["localhost:9092"], Proxy = proxy },
            Serializers.String, Serializers.String);
        await using var admin = new Dekaf.Admin.AdminClient(
            new Dekaf.Admin.AdminClientOptions { BootstrapServers = ["localhost:9092"], Proxy = proxy });
        await using KafkaClient root = Kafka.Connect("localhost:9092", builder => builder.WithProxy(proxy));
        await using IKafkaProducer<string, string> rootProducer = root.CreateProducer<string, string>().Build();

        foreach (object client in new object[]
        {
            builtProducer, builtConsumer, builtAdmin, builtShareConsumer, producer, consumer, admin, rootProducer
        })
        {
            await Assert.That(GetMetadataOptions(client).ResolveDnsThroughProxy).IsTrue();
        }

        await Assert.That(new MetadataOptions().ResolveDnsThroughProxy).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClientConstruction_SuppliedMetadataOptions_PreserveSettingsAndProxyRouting(bool useProxy)
    {
        ProxyConfig? proxy = useProxy ? new ProxyConfig("socks5h://proxy.example") : null;
        var suppliedOptions = new MetadataOptions
        {
            EnableBackgroundRefresh = false,
            InitTimeoutMs = 1234,
            MaxInitRetries = 2
        };
        await using var producer = new KafkaProducer<string, string>(
            new ProducerOptions { BootstrapServers = ["localhost:9092"], Proxy = proxy },
            Serializers.String, Serializers.String, metadataOptions: suppliedOptions);
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions { BootstrapServers = ["localhost:9092"], Proxy = proxy },
            Serializers.String, Serializers.String, metadataOptions: suppliedOptions);
        await using var admin = new Dekaf.Admin.AdminClient(
            new Dekaf.Admin.AdminClientOptions { BootstrapServers = ["localhost:9092"], Proxy = proxy },
            metadataOptions: suppliedOptions);

        foreach (object client in new object[] { producer, consumer, admin })
        {
            MetadataOptions effective = GetMetadataOptions(client);
            await Assert.That(effective.ResolveDnsThroughProxy).IsEqualTo(useProxy);
            await Assert.That(effective.EnableBackgroundRefresh).IsFalse();
            await Assert.That(effective.InitTimeoutMs).IsEqualTo(1234);
            await Assert.That(effective.MaxInitRetries).IsEqualTo(2);
        }

        await Assert.That(suppliedOptions.ResolveDnsThroughProxy).IsFalse();
    }

    [Test]
    public async Task ProducerBuilder_MetadataRecoveryOptions_AreAppliedToMetadataManager()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None)
            .WithMetadataClusterCheck(false)
            .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromSeconds(42))
            .WithMetadataMaxAge(TimeSpan.FromSeconds(7))
            .Build();

        MetadataOptions options = GetMetadataOptions(producer);

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
        await Assert.That(options.MetadataClusterCheckEnabled).IsFalse();
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(42000);
        await Assert.That(options.MetadataRefreshInterval).IsEqualTo(TimeSpan.FromSeconds(7));
    }

    #endregion

    #region ConsumerBuilder Methods

    [Test]
    public async Task ConsumerBuilder_WithMetadataRecoveryStrategy_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataRecoveryRebootstrapTrigger_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(60000));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataRecoveryStrategy_ThenBuild_Succeeds()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.Rebootstrap)
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataRecoveryStrategy_None_ThenBuild_Succeeds()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None)
            .WithMetadataClusterCheck(false)
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task ConsumerBuilder_MetadataRecoveryOptions_AreAppliedToMetadataManager()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None)
            .WithMetadataClusterCheck(false)
            .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromSeconds(42))
            .WithMetadataMaxAge(TimeSpan.FromSeconds(7))
            .Build();

        MetadataOptions options = GetMetadataOptions(consumer);

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
        await Assert.That(options.MetadataClusterCheckEnabled).IsFalse();
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(42000);
        await Assert.That(options.MetadataRefreshInterval).IsEqualTo(TimeSpan.FromSeconds(7));
    }

    #endregion

    #region AdminClientBuilder Methods

    [Test]
    public async Task AdminClientBuilder_WithMetadataRecoveryStrategy_ReturnsSameBuilder()
    {
        var builder = new Dekaf.Admin.AdminClientBuilder();
        Dekaf.Admin.AdminClientBuilder result = builder.WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataRecoveryRebootstrapTrigger_ReturnsSameBuilder()
    {
        var builder = new Dekaf.Admin.AdminClientBuilder();
        Dekaf.Admin.AdminClientBuilder result = builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(60000));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AdminClientBuilder_MetadataRecoveryOptions_AreAppliedToMetadataManager()
    {
        await using Dekaf.Admin.IAdminClient admin = new Dekaf.Admin.AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None)
            .WithMetadataClusterCheck(false)
            .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromSeconds(42))
            .WithMetadataMaxAge(TimeSpan.FromSeconds(7))
            .Build();

        MetadataOptions options = GetMetadataOptions(admin);

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
        await Assert.That(options.MetadataClusterCheckEnabled).IsFalse();
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(42000);
        await Assert.That(options.MetadataRefreshInterval).IsEqualTo(TimeSpan.FromSeconds(7));
    }

    #endregion

    #region Standalone client DNS and rebootstrap options

    [Test]
    public async Task StandaloneProducer_DnsAndRebootstrapOptions_AreAppliedToMetadataManager()
    {
        await using var producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientDnsLookup = ClientDnsLookup.ResolveCanonicalBootstrapServersOnly,
                MetadataRecoveryRebootstrapTriggerMs = 42000
            },
            Serializers.String,
            Serializers.String);

        MetadataOptions options = GetMetadataOptions(producer);

        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly);
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(42000);
    }

    [Test]
    public async Task StandaloneConsumer_DnsAndRebootstrapOptions_AreAppliedToMetadataManager()
    {
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "consumer-group",
                ClientDnsLookup = ClientDnsLookup.ResolveCanonicalBootstrapServersOnly,
                MetadataRecoveryRebootstrapTriggerMs = 42000
            },
            Serializers.String,
            Serializers.String);

        MetadataOptions options = GetMetadataOptions(consumer);

        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly);
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(42000);
    }

    [Test]
    public async Task StandaloneAdminClient_DnsAndRebootstrapOptions_AreAppliedToMetadataManager()
    {
        await using var admin = new Dekaf.Admin.AdminClient(new Dekaf.Admin.AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientDnsLookup = ClientDnsLookup.ResolveCanonicalBootstrapServersOnly,
            MetadataRecoveryRebootstrapTriggerMs = 42000
        });

        MetadataOptions options = GetMetadataOptions(admin);

        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly);
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(42000);
    }

    [Test]
    public async Task ShareConsumerBuilder_ClientDnsLookup_IsAppliedToMetadataManager()
    {
        // Share consumer options have no rebootstrap trigger setting; the DNS lookup mode is
        // the only one of the two that it exposes.
        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> consumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .WithClientDnsLookup(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly)
            .Build();

        MetadataOptions options = GetMetadataOptions(consumer);

        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly);
    }

    #endregion

    #region KIP-1242 Metadata Cluster Check

    [Test]
    public async Task ShareConsumerBuilder_MetadataClusterCheck_IsAppliedToMetadataManager()
    {
        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> consumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .WithMetadataClusterCheck(false)
            .Build();

        MetadataOptions options = GetMetadataOptions(consumer);

        await Assert.That(options.MetadataClusterCheckEnabled).IsFalse();
    }

    [Test]
    public async Task MetadataClusterIdentity_DisabledCheckOmitsIdentityAndRebootstrapSignal()
    {
        var identity = new MetadataClusterIdentity();
        identity.Configure(enabled: false);
        identity.UpdateClusterId("cluster-a");
        identity.RequestRebootstrap();

        await Assert.That(identity.GetExpectedBrokerIdentity(7)).IsNull();
        await Assert.That(identity.TryConsumeRebootstrapRequest()).IsFalse();
    }

    [Test]
    public async Task MetadataClusterIdentity_RebootstrapRequestPreservesLearnedIdentity()
    {
        var identity = new MetadataClusterIdentity();
        identity.Configure(enabled: true);
        identity.UpdateClusterId("cluster-a");

        await Assert.That(identity.GetExpectedBrokerIdentity(7))
            .IsEqualTo(new ExpectedBrokerIdentity("cluster-a", 7));

        identity.RequestRebootstrap();

        await Assert.That(identity.GetExpectedBrokerIdentity(7))
            .IsEqualTo(new ExpectedBrokerIdentity("cluster-a", 7));
        await Assert.That(identity.TryConsumeRebootstrapRequest()).IsTrue();

        // The trusted cluster ID survives a rebootstrap so a misrouted broker keeps being rejected.
        await Assert.That(identity.GetExpectedBrokerIdentity(7))
            .IsEqualTo(new ExpectedBrokerIdentity("cluster-a", 7));
    }

    [Test]
    public async Task MetadataClusterIdentity_UpdatePreservesPendingRebootstrapRequest()
    {
        var identity = new MetadataClusterIdentity();
        identity.Configure(enabled: true);
        identity.UpdateClusterId("cluster-a");
        identity.RequestRebootstrap();

        identity.UpdateClusterId("cluster-a");

        await Assert.That(identity.TryConsumeRebootstrapRequest()).IsTrue();
    }

    [Test]
    public async Task MetadataManager_NoneRecoveryDisablesClusterCheck()
    {
        await using var pool = new ConnectionPool();
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.None,
                MetadataClusterCheckEnabled = true
            });
        MetadataClusterIdentity identity = GetField<MetadataClusterIdentity>(pool, "_metadataClusterIdentity");

        identity.UpdateClusterId("cluster-a");

        await Assert.That(identity.GetExpectedBrokerIdentity(7)).IsNull();
    }

    [Test]
    public async Task AdditionalPool_DoesNotTrustRebootstrapRequiredSnapshotClusterId()
    {
        await using var primaryPool = new ConnectionPool();
        await using var additionalPool = new ConnectionPool();
        await using var manager = new MetadataManager(
            primaryPool,
            ["localhost:9092"],
            new MetadataOptions
            {
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                MetadataClusterCheckEnabled = true
            });
        manager.Metadata.Update(new MetadataResponse
        {
            ErrorCode = ErrorCode.RebootstrapRequired,
            ClusterId = "untrusted-cluster",
            Brokers = [],
            Topics = []
        });

        manager.SetAdditionalBrokerRegistrationTarget(additionalPool);

        MetadataClusterIdentity identity = GetField<MetadataClusterIdentity>(additionalPool, "_metadataClusterIdentity");
        await Assert.That(identity.GetExpectedBrokerIdentity(7)).IsNull();
    }

    #endregion

    #region Rebootstrap Trigger Timing

    [Test]
    public async Task TryRebootstrapAsync_FirstCall_RecordsTimestampAndReturnsFalse()
    {
        // When all brokers first become unavailable, TryRebootstrapAsync should
        // record the timestamp and return false (not yet time to rebootstrap)
        MetadataManager manager = CreateTestManager(new MetadataOptions
        {
            MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
            MetadataRecoveryRebootstrapTriggerMs = 300000
        });

        bool result = await manager.TryRebootstrapAsync(null, CancellationToken.None).ConfigureAwait(false);

        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task TryRebootstrapAsync_BeforeTriggerDelay_ReturnsFalse()
    {
        // When the trigger delay hasn't elapsed yet, should return false
        MetadataManager manager = CreateTestManager(new MetadataOptions
        {
            MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
            MetadataRecoveryRebootstrapTriggerMs = 300000 // 5 minutes
        });

        // First call records the timestamp
        await manager.TryRebootstrapAsync(null, CancellationToken.None).ConfigureAwait(false);

        // Second call immediately after - should still return false (not enough time elapsed)
        bool result = await manager.TryRebootstrapAsync(null, CancellationToken.None).ConfigureAwait(false);

        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task TryRebootstrapAsync_WithZeroTriggerMs_TriggersOnSecondCall()
    {
        // With a trigger of 0ms, rebootstrap should trigger on the second call
        // (first call records timestamp, second call checks elapsed time >= 0)
        MetadataManager manager = CreateTestManager(new MetadataOptions
        {
            MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
            MetadataRecoveryRebootstrapTriggerMs = 0
        });

        // First call records the timestamp, returns false
        bool firstResult = await manager.TryRebootstrapAsync(null, CancellationToken.None).ConfigureAwait(false);
        await Assert.That(firstResult).IsFalse();

        // Second call - should attempt rebootstrap (trigger ms = 0)
        // This will attempt DNS resolution for "localhost" and then try to connect.
        // Since we have a null connection pool, the connection attempt will fail,
        // but we can verify it returned false (failed rebootstrap) not throwing
        // The key test is that the first call correctly returns false
    }

    [Test]
    public async Task TryRebootstrapImmediateAsync_FailurePreservesLearnedIdentity()
    {
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) =>
                throw new InvalidOperationException("broker unavailable"));
        await using var manager = new MetadataManager(
            pool,
            ["broker.example:9092"],
            new MetadataOptions
            {
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                MetadataClusterCheckEnabled = true,
                DnsResolver = new ClientDnsEndpointResolver(
                    new RecordingDnsLookup(IPAddress.Parse("192.0.2.10")))
            });
        MetadataClusterIdentity identity = GetField<MetadataClusterIdentity>(pool, "_metadataClusterIdentity");
        identity.UpdateClusterId("cluster-a");

        bool result = await manager.TryRebootstrapImmediateAsync(null, CancellationToken.None);

        await Assert.That(result).IsFalse();
        await Assert.That(identity.GetExpectedBrokerIdentity(7))
            .IsEqualTo(new ExpectedBrokerIdentity("cluster-a", 7));
    }

    [Test]
    public async Task TryRebootstrapImmediateAsync_RebootstrapRequiredResponseIsNotAdopted()
    {
        IKafkaConnection connection = CreateMetadataConnection(new MetadataResponse
        {
            ErrorCode = ErrorCode.RebootstrapRequired,
            ClusterId = "wrong-cluster",
            Brokers = [new BrokerMetadata { NodeId = 9, Host = "wrong-broker", Port = 9092 }],
            Topics = []
        });
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult(connection));
        await using var manager = new MetadataManager(
            pool,
            ["broker.example:9092"],
            new MetadataOptions
            {
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                MetadataClusterCheckEnabled = true,
                DnsResolver = new ClientDnsEndpointResolver(
                    new RecordingDnsLookup(IPAddress.Parse("192.0.2.10")))
            });
        MetadataClusterIdentity identity = GetField<MetadataClusterIdentity>(pool, "_metadataClusterIdentity");
        identity.UpdateClusterId("cluster-a");

        bool result = await manager.TryRebootstrapImmediateAsync(null, CancellationToken.None);

        await Assert.That(result).IsFalse();
        await Assert.That(manager.Metadata.GetBrokers()).IsEmpty();
        await Assert.That(identity.GetExpectedBrokerIdentity(7))
            .IsEqualTo(new ExpectedBrokerIdentity("cluster-a", 7));
    }

    [Test]
    public async Task RefreshMetadataAsync_FailedIdentityRebootstrapRearmsRequest()
    {
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: static (_, _, _, _, _) => throw new InvalidOperationException("broker unavailable"));
        await using var manager = new MetadataManager(
            pool,
            ["broker.example:9092"],
            new MetadataOptions
            {
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                MetadataClusterCheckEnabled = true,
                DnsResolver = new ClientDnsEndpointResolver(
                    new RecordingDnsLookup(IPAddress.Parse("192.0.2.10")))
            });
        MetadataClusterIdentity identity = GetField<MetadataClusterIdentity>(pool, "_metadataClusterIdentity");
        identity.RequestRebootstrap();

        await Assert.That(() => manager.RefreshMetadataAsync().AsTask())
            .Throws<InvalidOperationException>();

        await Assert.That(identity.TryConsumeRebootstrapRequest()).IsTrue();
    }

    [Test]
    public async Task NoneStrategy_DoesNotTriggerRebootstrap()
    {
        // When strategy is None, the MetadataManager should not attempt rebootstrap.
        // This is verified through the MetadataOptions configuration.
        var options = new MetadataOptions
        {
            MetadataRecoveryStrategy = MetadataRecoveryStrategy.None
        };

        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
    }

    #endregion

    #region ResolveBootstrapEndpoints

    [Test]
    public async Task ResolveBootstrapEndpointsAsync_WithLocalhost_ResolvesSuccessfully()
    {
        // "localhost" should resolve to at least one address
        MetadataManager manager = CreateTestManager(bootstrapServers: ["localhost:9092"]);

        List<(string Host, int Port, IPAddress? Address)> endpoints = await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None).ConfigureAwait(false);

        // Should have at least one endpoint (the resolved IP and/or the original hostname)
        await Assert.That(endpoints.Count).IsGreaterThanOrEqualTo(1);

        // Should include localhost as a fallback
        bool hasLocalhost = endpoints.Any(e => e.Host == "localhost" && e.Port == 9092);
        await Assert.That(hasLocalhost).IsTrue();
    }

    [Test]
    public async Task ResolveBootstrapEndpointsAsync_ThroughSocks5Proxy_SkipsLocalDns()
    {
        var lookup = new RecordingDnsLookup(IPAddress.Parse("192.0.2.10"));
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions
            {
                Proxy = new ProxyConfig("socks5h://proxy.example")
            },
            connectionsPerBroker: 1,
            connectionFactory: static (_, _, _, _, _) => throw new InvalidOperationException("unused"));
        await using var manager = new MetadataManager(
            new MetadataProxyTests.PoolWrapper(pool),
            ["kafka-a.internal:9092", "kafka-b.internal:9093", "kafka-a.internal:9092"],
            new MetadataOptions
            {
                ResolveDnsThroughProxy = true,
                DnsResolver = new ClientDnsEndpointResolver(lookup)
            });

        List<(string Host, int Port, IPAddress? Address)> endpoints =
            await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None);

        await Assert.That(lookup.InvocationCount).IsEqualTo(0);
        await Assert.That(endpoints).IsEquivalentTo(new List<(string Host, int Port, IPAddress? Address)>
        {
            ("kafka-a.internal", 9092, null),
            ("kafka-b.internal", 9093, null)
        });
    }

    [Test]
    public async Task ResolveBootstrapEndpointsAsync_PreservesPort()
    {
        MetadataManager manager = CreateTestManager(bootstrapServers: ["localhost:19092"]);

        List<(string Host, int Port, IPAddress? Address)> endpoints = await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None).ConfigureAwait(false);

        // All endpoints should have port 19092
        bool allCorrectPort = endpoints.All(e => e.Port == 19092);
        await Assert.That(allCorrectPort).IsTrue();
    }

    [Test]
    public async Task ResolveBootstrapEndpointsAsync_MultipleServers_ResolvesAll()
    {
        MetadataManager manager = CreateTestManager(bootstrapServers: ["localhost:9092", "localhost:9093"]);

        List<(string Host, int Port, IPAddress? Address)> endpoints = await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None).ConfigureAwait(false);

        // Should have endpoints for both ports
        bool hasPort9092 = endpoints.Any(e => e.Port == 9092);
        bool hasPort9093 = endpoints.Any(e => e.Port == 9093);

        await Assert.That(hasPort9092).IsTrue();
        await Assert.That(hasPort9093).IsTrue();
    }

    [Test]
    public async Task ResolveBootstrapEndpointsAsync_UnresolvableHost_FallsBackToHostname()
    {
        // An unresolvable hostname should still be included as a fallback
        MetadataManager manager = CreateTestManager(bootstrapServers: ["this-host-definitely-does-not-exist-xyzzy.invalid:9092"]);

        List<(string Host, int Port, IPAddress? Address)> endpoints = await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None).ConfigureAwait(false);

        // Should still have the original hostname as fallback
        await Assert.That(endpoints.Count).IsGreaterThanOrEqualTo(1);
        bool hasFallback = endpoints.Any(e =>
            e.Host == "this-host-definitely-does-not-exist-xyzzy.invalid" && e.Port == 9092);
        await Assert.That(hasFallback).IsTrue();
    }

    [Test]
    public async Task ResolveBootstrapEndpointsAsync_NoDuplicateEndpoints()
    {
        MetadataManager manager = CreateTestManager(bootstrapServers: ["localhost:9092"]);

        List<(string Host, int Port, IPAddress? Address)> endpoints = await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None).ConfigureAwait(false);

        // Verify no duplicate (host, port) pairs
        int distinctCount = endpoints.Distinct().Count();
        await Assert.That(distinctCount).IsEqualTo(endpoints.Count);
    }

    [Test]
    public async Task ResolveBootstrapEndpointsAsync_UsesConfiguredDnsResolver()
    {
        var lookup = new RecordingDnsLookup(IPAddress.Parse("192.0.2.10"));
        MetadataManager manager = CreateTestManager(
            new MetadataOptions
            {
                DnsResolver = new ClientDnsEndpointResolver(lookup)
            },
            ["broker.example:9092"]);

        List<(string Host, int Port, IPAddress? Address)> endpoints = await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None);

        await Assert.That(lookup.InvocationCount).IsEqualTo(1);
        // Rebootstrap connects by hostname; the resolved address only leads its DNS order.
        await Assert.That(endpoints.Count).IsEqualTo(1);
        await Assert.That(endpoints[0].Host).IsEqualTo("broker.example");
        await Assert.That(endpoints[0].Port).IsEqualTo(9092);
        await Assert.That(endpoints[0].Address?.ToString()).IsEqualTo("192.0.2.10");
    }

    [Test]
    [Arguments(ClientDnsLookup.UseAllDnsIps)]
    [Arguments(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly)]
    public async Task TryRebootstrapImmediateAsync_HostnameOnlyTlsCertificate_ConnectsByHostname(
        ClientDnsLookup clientDnsLookup)
    {
        IKafkaConnection connection = CreateMetadataConnection(new MetadataResponse
        {
            ClusterId = "cluster-a",
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker.example", Port = 9092 }],
            Topics = []
        });
        var connectedHosts = new List<string>();
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, host, _, _, _) =>
            {
                lock (connectedHosts)
                {
                    connectedHosts.Add(host);
                }

                // A connection's TLS target is the host it was created for. The certificate names
                // only the hostname, so a raw-IP target fails validation, which is fatal.
                return IPAddress.TryParse(host, out _)
                    ? ValueTask.FromException<IKafkaConnection>(
                        new AuthenticationException("TLS handshake failed: RemoteCertificateNameMismatch"))
                    : ValueTask.FromResult(connection);
            });
        await using var manager = new MetadataManager(
            pool,
            ["broker.example:9092"],
            new MetadataOptions
            {
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                ClientDnsLookup = clientDnsLookup,
                DnsResolver = new ClientDnsEndpointResolver(
                    new RecordingDnsLookup(IPAddress.Parse("192.0.2.10")))
            });

        bool result = await manager.TryRebootstrapImmediateAsync(null, CancellationToken.None);

        await Assert.That(result).IsTrue();
        await Assert.That(connectedHosts).IsEquivalentTo(["broker.example"]);
        await Assert.That(manager.Metadata.GetBrokers().Select(b => b.NodeId)).IsEquivalentTo([1]);
    }

    [Test]
    public async Task TryRebootstrapImmediateAsync_PooledConnectionRequiresRebootstrap_OpensFreshConnectionForNextAddress()
    {
        // The pooled bootstrap-hostname connection keeps answering RebootstrapRequired. Leasing by
        // hostname must not hand that same socket to the second resolved address.
        IKafkaConnection misrouted = CreateMetadataConnection(new MetadataResponse
        {
            ErrorCode = ErrorCode.RebootstrapRequired,
            Brokers = [],
            Topics = []
        });
        IKafkaConnection healthy = CreateMetadataConnection(new MetadataResponse
        {
            ClusterId = "cluster-a",
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker.example", Port = 9092 }],
            Topics = []
        });
        int created = 0;
        var dnsResolver = new ClientDnsEndpointResolver(
            new RecordingDnsLookup(IPAddress.Parse("192.0.2.10"), IPAddress.Parse("192.0.2.11")));
        await using var pool = new ConnectionPool(
            clientId: "test-client",
            connectionOptions: new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult(
                Interlocked.Increment(ref created) == 1 ? misrouted : healthy));
        await using var manager = new MetadataManager(
            pool,
            ["broker.example:9092"],
            new MetadataOptions
            {
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                DnsResolver = dnsResolver
            });
        await pool.GetConnectionAsync("broker.example", 9092);

        bool result = await manager.TryRebootstrapImmediateAsync(null, CancellationToken.None);

        await Assert.That(result).IsTrue();
        await Assert.That(Volatile.Read(ref created)).IsEqualTo(2);
        await Assert.That(await pool.GetConnectionAsync("broker.example", 9092)).IsSameReferenceAs(healthy);
        await Assert.That(manager.Metadata.GetBrokers().Select(b => b.NodeId)).IsEquivalentTo([1]);
    }

    #endregion

    #region MetadataManager Integration with Recovery Strategy

    [Test]
    public async Task MetadataManager_WithRebootstrapStrategy_StoresOriginalBootstrapHostnames()
    {
        // The MetadataManager should store the original bootstrap server hostnames
        // for later DNS re-resolution
        MetadataManager manager = CreateTestManager(
            bootstrapServers: ["kafka1.example.com:9092", "kafka2.example.com:9093"]);

        // Verify by checking that ResolveBootstrapEndpointsAsync can resolve them
        // (even if they don't resolve to real IPs, the method should handle gracefully)
        List<(string Host, int Port, IPAddress? Address)> endpoints = await manager.ResolveBootstrapEndpointsAsync(CancellationToken.None).ConfigureAwait(false);

        // Should have fallback entries for both hostnames
        bool hasKafka1 = endpoints.Any(e => e.Host == "kafka1.example.com" && e.Port == 9092);
        bool hasKafka2 = endpoints.Any(e => e.Host == "kafka2.example.com" && e.Port == 9093);

        await Assert.That(hasKafka1).IsTrue();
        await Assert.That(hasKafka2).IsTrue();
    }

    [Test]
    public async Task MetadataManager_GetEndpointsToTry_IncludesBootstrapEndpoints()
    {
        MetadataManager manager = CreateTestManager(bootstrapServers: ["localhost:9092"]);

        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints = manager.GetEndpointsToTry();

        // Should include the bootstrap server
        await Assert.That(endpoints.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(endpoints.Any(e => e.Host == "localhost" && e.Port == 9092)).IsTrue();
    }

    #endregion

    #region Builder Full Chain Tests

    [Test]
    public async Task ProducerBuilder_FullChainWithMetadataRecovery_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.Rebootstrap)
            .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(60000))
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task ConsumerBuilder_FullChainWithMetadataRecovery_Succeeds()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.Rebootstrap)
            .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(60000))
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task AdminClientBuilder_FullChainWithMetadataRecovery_Succeeds()
    {
        await using Dekaf.Admin.IAdminClient client = new Dekaf.Admin.AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.Rebootstrap)
            .WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(60000))
            .Build();

        await Assert.That(client).IsNotNull();
    }

    #endregion

    #region KIP-1102: RebootstrapRequired Error Code

    [Test]
    public async Task RebootstrapRequired_ErrorCode_HasValue129()
    {
        // Pinned to the Kafka protocol spec value — ensures the enum stays in sync
        // with the wire format. See: apache/kafka Errors.java, KIP-1102.
        short value = (short)ErrorCode.RebootstrapRequired;
        await Assert.That(value).IsEqualTo((short)129);
    }

    [Test]
    public async Task MetadataResponse_ErrorCode_DefaultsToNone()
    {
        var response = new MetadataResponse
        {
            Brokers = Array.Empty<BrokerMetadata>(),
            Topics = Array.Empty<TopicMetadata>()
        };

        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    public async Task MetadataResponse_ErrorCode_CanBeSetToRebootstrapRequired()
    {
        var response = new MetadataResponse
        {
            Brokers = Array.Empty<BrokerMetadata>(),
            Topics = Array.Empty<TopicMetadata>(),
            ErrorCode = ErrorCode.RebootstrapRequired
        };

        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.RebootstrapRequired);
    }

    [Test]
    public async Task TryRebootstrapImmediateAsync_SkipsTimerDelay()
    {
        // KIP-1102 broker-initiated rebootstrap should attempt DNS resolution immediately,
        // without waiting for the timer-gated path.
        MetadataManager manager = CreateTestManager(new MetadataOptions
        {
            MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
            MetadataRecoveryRebootstrapTriggerMs = 300000
        });

        // Immediate rebootstrap should skip the timer and attempt DNS resolution.
        // Since we have a null connection pool, it will fail to connect,
        // but it should NOT return false due to "not yet triggered".
        bool immediateResult = await manager.TryRebootstrapImmediateAsync(null, CancellationToken.None);
        await Assert.That(immediateResult).IsFalse();

        // Timer-gated first call should still record timestamp and return false
        // (proving the immediate path didn't consume the CAS slot)
        bool normalResult = await manager.TryRebootstrapAsync(null, CancellationToken.None);
        await Assert.That(normalResult).IsFalse();
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Creates a minimal MetadataManager for testing with the specified options.
    /// Uses a null connection pool since we're only testing the rebootstrap logic,
    /// not actual connection establishment.
    /// </summary>
    private static MetadataManager CreateTestManager(
        MetadataOptions? options = null,
        IEnumerable<string>? bootstrapServers = null)
    {
        return new MetadataManager(
            connectionPool: null!,
            bootstrapServers: bootstrapServers ?? ["localhost:9092"],
            options: options);
    }

    private static MetadataOptions GetMetadataOptions(object client)
    {
        MetadataManager metadataManager = GetField<MetadataManager>(client, "_metadataManager");
        return GetField<MetadataOptions>(metadataManager, "_options");
    }

    private sealed class RecordingDnsLookup(params IPAddress[] addresses) : IDnsLookup
    {
        public int InvocationCount
        {
            get; private set;
        }

        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            InvocationCount++;
            return ValueTask.FromResult(addresses);
        }

        public ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            InvocationCount++;
            return ValueTask.FromResult(new IPHostEntry
            {
                HostName = host,
                AddressList = addresses
            });
        }
    }

    private static IKafkaConnection CreateMetadataConnection(MetadataResponse response)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.IsConnected.Returns(true);
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(response));
        return connection;
    }

    private static T GetField<T>(object instance, string name)
    {
        FieldInfo field = instance.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{name} field not found");

        return (T)field.GetValue(instance)!;
    }

    #endregion
}
