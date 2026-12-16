using System.Net.Security;
using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.ShareConsumer;
using Dekaf.Streams;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Unit.Builder;

public sealed class KafkaClientBuilderTests
{
    [Test]
    public async Task RootClient_TracksConsumerAndShareConsumerSubscriptionChanges()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>("group").Build();
        MetadataManager manager = GetField<MetadataManager>(consumer, "_metadataManager");
        SharedTopicInterests interests = manager.SharedTopics!;
        consumer.Subscribe("orders");
        await using (IKafkaShareConsumer<string, string> share = client.CreateShareConsumer<string, string>("shared").Build())
        {
            share.Subscribe("orders", "payments");
            await Assert.That(interests.GetTopics()!).IsEquivalentTo(["orders", "payments"]);
            consumer.Subscribe(static name => name.StartsWith("orders", StringComparison.Ordinal));
            await Assert.That(interests.GetTopics()).IsNull();
            consumer.Subscribe("orders");
            share.Subscribe("shipments");
            await Assert.That(interests.GetTopics()!).IsEquivalentTo(["orders", "shipments"]);
        }

        await Assert.That(interests.GetTopics()!).IsEquivalentTo(["orders"]);
    }

    [Test]
    public async Task RootClient_CreatedStreamsGroupMemberUsesSharedInfrastructure()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        await using IStreamsGroupMember member = client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = "streams-group",
            InstanceId = "instance-1"
        });

        MetadataManager producerMetadata = GetField<MetadataManager>(producer, "_metadataManager");
        MetadataManager memberMetadata = GetField<MetadataManager>(member, "_metadataManager");

        await Assert.That(ReferenceEquals(producerMetadata, memberMetadata)).IsTrue();
        await Assert.That(member.GroupId).IsEqualTo("streams-group");
        await Assert.That(member.InstanceId).IsEqualTo("instance-1");
    }

    [Test]
    public async Task RootClient_MetadataClusterCheck_IsAppliedToSharedMetadataManager()
    {
        await using KafkaClient client = new KafkaClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataClusterCheck(false)
            .Build();
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        MetadataManager manager = GetField<MetadataManager>(producer, "_metadataManager");
        MetadataOptions options = GetField<MetadataOptions>(manager, "_options");

        await Assert.That(options.MetadataClusterCheckEnabled).IsFalse();
    }

    [Test]
    [Arguments(null)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RootClient_AllowAutoCreateTopics_UsesRoleDefaultsUnlessConfigured(bool? allow)
    {
        KafkaClientBuilder builder = new KafkaClientBuilder().WithBootstrapServers("localhost:9092");
        if (allow.HasValue)
        {
            builder.WithAllowAutoCreateTopics(allow.Value);
        }

        await using KafkaClient client = builder.Build();
        await using IAdminClient admin = client.CreateAdminClient().Build();
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>().Build();

        MetadataManager manager = GetField<MetadataManager>(producer, "_metadataManager");
        MetadataOptions options = GetField<MetadataOptions>(manager, "_options");

        await Assert.That(options.AllowAutoTopicCreation).IsEqualTo(allow ?? true);
        await Assert.That(GetField<ConsumerOptions>(consumer, "_options").AllowAutoCreateTopics).IsEqualTo(allow ?? false);
        await Assert.That(((IAdminClientConfigurationInfo)admin).AllowAutoTopicCreation).IsEqualTo(allow ?? false);
    }

    [Test]
    public async Task RootClient_MetricsPushDisabled_DisablesTelemetryUnlessChildReenablesIt()
    {
        await using KafkaClient client = new KafkaClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithMetricsPush(false)
            .Build();
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>("group-a").Build();
        await using IAdminClient admin = client.CreateAdminClient().Build();
        await using IKafkaProducer<string, string> reenabled = client.CreateProducer<string, string>().WithMetricsPush(true).Build();

        await Assert.That(GetField<ClientTelemetryManager>(producer, "_telemetryManager").IsDisabled).IsTrue();
        await Assert.That(GetField<ClientTelemetryManager>(consumer, "_telemetryManager").IsDisabled).IsTrue();
        await Assert.That(GetField<ClientTelemetryManager>(admin, "_telemetryManager").IsDisabled).IsTrue();
        await Assert.That(GetField<ClientTelemetryManager>(reenabled, "_telemetryManager").IsDisabled).IsFalse();
    }

    [Test]
    public async Task StandaloneBuilders_WithMetricsPushFalse_DisableTelemetry()
    {
        await using IKafkaProducer<string, string> producer = new ProducerBuilder<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetricsPush(false)
            .Build();
        await using IKafkaConsumer<string, string> consumer = new ConsumerBuilder<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetricsPush(false)
            .Build();
        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithMetricsPush(false)
            .Build();
        await using IKafkaProducer<string, string> defaultProducer = new ProducerBuilder<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(GetField<ClientTelemetryManager>(producer, "_telemetryManager").IsDisabled).IsTrue();
        await Assert.That(GetField<ClientTelemetryManager>(consumer, "_telemetryManager").IsDisabled).IsTrue();
        await Assert.That(GetField<ClientTelemetryManager>(admin, "_telemetryManager").IsDisabled).IsTrue();
        await Assert.That(GetField<ClientTelemetryManager>(defaultProducer, "_telemetryManager").IsDisabled).IsFalse();
    }

    [Test]
    public async Task RootClient_CreatedClients_ShareMetadataAndUseRoleAppropriateConnectionPools()
    {
        await using KafkaClient client = Kafka.Connect("broker1:9092,broker2:9092");
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>("group-a").Build();
        await using Dekaf.Admin.IAdminClient admin = client.CreateAdminClient().Build();

        ConnectionPool producerPool = GetField<ConnectionPool>(producer, "_connectionPool");
        IConnectionPool consumerPool = GetField<IConnectionPool>(consumer, "_connectionPool");
        IConnectionPool adminPool = GetField<IConnectionPool>(admin, "_connectionPool");

        await Assert.That(ReferenceEquals(producerPool, consumerPool)).IsFalse();
        await Assert.That(ReferenceEquals(producerPool, adminPool)).IsTrue();
        await Assert.That(GetField<bool>(producerPool, "_responseMemoryAdmissionsEnabled")).IsFalse();
        await Assert.That(GetField<bool>(consumerPool, "_responseMemoryAdmissionsEnabled")).IsTrue();

        MetadataManager producerMetadata = GetField<MetadataManager>(producer, "_metadataManager");
        MetadataManager consumerMetadata = GetField<MetadataManager>(consumer, "_metadataManager");
        MetadataManager adminMetadata = GetField<MetadataManager>(admin, "_metadataManager");

        await Assert.That(ReferenceEquals(producerMetadata, consumerMetadata)).IsTrue();
        await Assert.That(ReferenceEquals(producerMetadata, adminMetadata)).IsTrue();
    }

    [Test]
    [Arguments(false, 100)]
    [Arguments(true, 5)]
    public async Task RootClient_CreatedProducer_PreservesDefaultMaxInFlight(bool enableIdempotence, int expected)
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>()
            .WithIdempotence(enableIdempotence)
            .Build();

        ProducerOptions options = GetField<ProducerOptions>(producer, "_options");
        ConnectionPool pool = GetField<ConnectionPool>(producer, "_connectionPool");

        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(expected);
        await Assert.That(pool.EffectiveConnectionOptions.MaxInFlightRequestsPerConnection).IsEqualTo(5);
    }

    [Test]
    [Arguments(1, false, 1)]
    [Arguments(1, true, 1)]
    [Arguments(3, false, 3)]
    [Arguments(3, true, 3)]
    [Arguments(5, false, 5)]
    [Arguments(12, false, 12)]
    [Arguments(12, true, 5)]
    public async Task RootClient_MaxInFlight_ConfiguresCreatedProducer(int maxInFlight, bool enableIdempotence, int expected)
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithMaxInFlightRequestsPerConnection(maxInFlight));
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>()
            .WithIdempotence(enableIdempotence)
            .Build();

        ProducerOptions options = GetField<ProducerOptions>(producer, "_options");
        ConnectionPool pool = GetField<ConnectionPool>(producer, "_connectionPool");

        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(expected);
        await Assert.That(pool.EffectiveConnectionOptions.MaxInFlightRequestsPerConnection).IsEqualTo(maxInFlight);
    }

    [Test]
    public async Task RootClient_CreatedProducer_UsesDefaultAdaptiveMaximumOf3()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ProducerOptions options = GetField<ProducerOptions>(producer, "_options");

        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(3);
    }

    [Test]
    public async Task RootClient_StaticSasl_CopiesProducerAuthModeWithoutCredentials()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithSaslScramSha256("user", "password"));
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ProducerOptions options = GetField<ProducerOptions>(producer, "_options");

        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha256);
        await Assert.That(options.UsesDynamicSaslCredentials).IsFalse();
        await Assert.That(options.SaslUsername).IsNull();
        await Assert.That(options.SaslPassword).IsNull();
    }

    [Test]
    public async Task RootClient_DynamicSasl_CopiesProducerAuthModeWithoutProvider()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithSaslPlain(static _ => ValueTask.FromResult(new SaslCredentials("user", "password"))));
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ProducerOptions options = GetField<ProducerOptions>(producer, "_options");

        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.Plain);
        await Assert.That(options.UsesDynamicSaslCredentials).IsTrue();
        await Assert.That(options.SaslCredentialProvider is null).IsTrue();
    }

    [Test]
    public async Task RootClient_Gssapi_CreatesProducerUsingSharedConfiguration()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithGssapi(new GssapiConfig()));
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ProducerOptions options = GetField<ProducerOptions>(producer, "_options");

        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.Gssapi);
        await Assert.That(options.GssapiConfig).IsNull();
    }

    [Test]
    public async Task RootClient_CreatedConsumer_UsesDefaultAdaptiveMaximumOf4()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>().Build();

        ConsumerOptions options = GetField<ConsumerOptions>(consumer, "_options");

        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(4);
    }

    [Test]
    public async Task RootClient_InitialWidthAboveImplicitMaximum_ExpandsMaximum()
    {
        await using KafkaClient client = Kafka.Connect()
            .WithBootstrapServers("localhost:9092")
            .WithConnectionsPerBroker(5)
            .Build();
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ProducerOptions options = GetField<ProducerOptions>(producer, "_options");

        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(5);
        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(5);
    }

    [Test]
    public async Task RootClient_InitialWidthAboveExplicitMaximum_ThrowsOnBuild()
    {
        await Assert.That(() => Kafka.Connect()
                .WithBootstrapServers("localhost:9092")
                .WithMaxConnectionsPerBroker(3)
                .WithConnectionsPerBroker(5)
                .Build())
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RootClient_CreatedProducer_DisposeDoesNotDisposeSharedPool()
    {
        KafkaClient client = Kafka.Connect("localhost:9092");
        IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        ConnectionPool pool = GetField<ConnectionPool>(producer, "_connectionPool");

        await producer.DisposeAsync();

        await Assert.That(GetField<int>(pool, "_disposed")).IsEqualTo(0);

        await client.DisposeAsync();

        await Assert.That(GetField<int>(pool, "_disposed")).IsEqualTo(1);
    }

    [Test]
    public async Task RootClient_CreatedConsumer_DisposeDoesNotDisposeSharedConsumerPool()
    {
        KafkaClient client = Kafka.Connect("localhost:9092");
        IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>().Build();
        ConnectionPool pool = GetField<ConnectionPool>(consumer, "_connectionPool");

        await consumer.DisposeAsync();

        await Assert.That(GetField<int>(pool, "_disposed")).IsEqualTo(0);

        await client.DisposeAsync();

        await Assert.That(GetField<int>(pool, "_disposed")).IsEqualTo(1);
    }

    [Test]
    public async Task RootClient_CreatedBuilders_RejectBootstrapOverrides()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");

        await Assert.That(() => client.CreateProducer<string, string>().WithBootstrapServers("other:9092"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithBootstrapServers("other:9092"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithBootstrapServers("other:9092"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithBootstrapServers("other:9092"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithBootstrapControllers("controller:9093"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RootClient_CreatedBuilders_RejectConnectionOverrides()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");

        await Assert.That(() => client.CreateProducer<string, string>().UseTls())
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithSaslPlain("user", "pass"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithSocketSendBufferBytes(4096))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithConnectionsPerBroker(2))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithMetadataClusterCheck(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithAllowAutoCreateTopics(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithMetadataMaxAge(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithReconnectBackoff(TimeSpan.FromMilliseconds(100)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithRetryBackoff(TimeSpan.FromMilliseconds(100)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithConnectionsMaxIdle(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithConnectionTimeout(TimeSpan.FromSeconds(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithConnectionTimeoutMax(TimeSpan.FromSeconds(2)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithTcpKeepAlive(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithRemoteCertificateValidationCallback(AcceptCertificate))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>().WithClientDnsLookup(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateProducer<string, string>()
                .WithDnsResolver(new ClientDnsEndpointResolver(new SystemDnsLookup())))
            .Throws<InvalidOperationException>();

        await Assert.That(() => client.CreateConsumer<string, string>().UseTls())
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithSaslPlain("user", "pass"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithSocketSendBufferBytes(4096))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithSocketReceiveBufferBytes(4096))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithConnectionsPerBroker(2))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithMetadataClusterCheck(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithAllowAutoCreateTopics(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithMetadataMaxAge(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithReconnectBackoff(TimeSpan.FromMilliseconds(100)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithRetryBackoff(TimeSpan.FromMilliseconds(100)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithConnectionsMaxIdle(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithConnectionTimeout(TimeSpan.FromSeconds(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithConnectionTimeoutMax(TimeSpan.FromSeconds(2)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithTcpKeepAlive(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithRemoteCertificateValidationCallback(AcceptCertificate))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithClientDnsLookup(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly))
            .Throws<InvalidOperationException>();

        await Assert.That(() => client.CreateShareConsumer<string, string>().WithTls())
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithTlsConfig(new TlsConfig()))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithGssapiConfig(new GssapiConfig()))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithSaslScram256("user", "pass"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>()
            .WithSaslScram256(static _ => ValueTask.FromResult(new SaslCredentials("user", "password"))))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithSaslScram512("user", "pass"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>()
            .WithSaslScram512(static _ => ValueTask.FromResult(new SaslCredentials("user", "password"))))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithSaslScram512DelegationToken("token-id", "token-hmac"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithSaslPlain("user", "pass"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithSocketReceiveBufferBytes(4096))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithConnectionsPerBroker(2))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithMetadataClusterCheck(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithReconnectBackoff(TimeSpan.FromMilliseconds(100)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithRetryBackoff(TimeSpan.FromMilliseconds(100)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithConnectionsMaxIdle(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithConnectionTimeout(TimeSpan.FromSeconds(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithConnectionTimeoutMax(TimeSpan.FromSeconds(2)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithTcpKeepAlive(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithRemoteCertificateValidationCallback(AcceptCertificate))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithClientDnsLookup(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly))
            .Throws<InvalidOperationException>();

        await Assert.That(() => client.CreateAdminClient().UseTls())
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithSaslPlain("user", "pass"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithMetadataRecoveryStrategy(MetadataRecoveryStrategy.None))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithMetadataClusterCheck(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithMetadataMaxAge(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithReconnectBackoff(TimeSpan.FromMilliseconds(100)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithRetryBackoff(TimeSpan.FromMilliseconds(100)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithConnectionsMaxIdle(TimeSpan.FromMinutes(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithConnectionTimeout(TimeSpan.FromSeconds(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithConnectionTimeoutMax(TimeSpan.FromSeconds(2)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithTcpKeepAlive(false))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithRemoteCertificateValidationCallback(AcceptCertificate))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithClientDnsLookup(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RootClient_WithReconnectBackoff_ConfiguresSharedConnectionPool()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithReconnectBackoff(TimeSpan.FromMilliseconds(123))
            .WithReconnectBackoffMax(TimeSpan.FromMilliseconds(456)));

        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ConnectionPool pool = GetField<ConnectionPool>(producer, "_connectionPool");

        await Assert.That(pool.EffectiveConnectionOptions.ReconnectBackoff).IsEqualTo(TimeSpan.FromMilliseconds(123));
        await Assert.That(pool.EffectiveConnectionOptions.ReconnectBackoffMax).IsEqualTo(TimeSpan.FromMilliseconds(456));
    }

    [Test]
    public async Task RootClient_WithRetryBackoff_ConfiguresCreatedClients()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithRetryBackoff(TimeSpan.FromMilliseconds(123))
            .WithRetryBackoffMax(TimeSpan.FromMilliseconds(456)));
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>("group").Build();

        ProducerOptions producerOptions = GetField<ProducerOptions>(producer, "_options");
        ConsumerOptions consumerOptions = GetField<ConsumerOptions>(consumer, "_options");

        await Assert.That(producerOptions.RetryBackoffMs).IsEqualTo(123);
        await Assert.That(producerOptions.RetryBackoffMaxMs).IsEqualTo(456);
        await Assert.That(consumerOptions.RetryBackoffMs).IsEqualTo(123);
        await Assert.That(consumerOptions.RetryBackoffMaxMs).IsEqualTo(456);
    }

    [Test]
    public async Task RootClient_WithConnectionsMaxIdle_ConfiguresSharedConnectionPool()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithConnectionsMaxIdle(TimeSpan.FromMilliseconds(1234)));

        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ConnectionPool pool = GetField<ConnectionPool>(producer, "_connectionPool");

        await Assert.That(pool.EffectiveConnectionOptions.ConnectionsMaxIdleMs).IsEqualTo(1234);
    }

    [Test]
    public async Task RootClient_WithClientDnsLookup_ConfiguresSharedConnectionPool()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithClientDnsLookup(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly));
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ConnectionPool pool = GetField<ConnectionPool>(producer, "_connectionPool");

        await Assert.That(pool.EffectiveConnectionOptions.ClientDnsLookup)
            .IsEqualTo(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly);
    }

    [Test]
    public async Task RootClient_ConsumerConnectionPool_UsesAdaptiveFetchResponseBufferCeiling()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>().Build();

        ConnectionPool pool = GetField<ConnectionPool>(consumer, "_connectionPool");
        ResponseBufferPool responseBufferPool = GetField<ResponseBufferPool>(pool, "_responseBufferPool");

        await Assert.That(responseBufferPool.MaxArrayLength)
            .IsEqualTo(200 * 1024 * 1024 + ResponseBufferPool.ProtocolOverheadBytes);
    }

    [Test]
    public async Task MetadataManager_BrokerCountCallbacks_AreMulticast()
    {
        await using var metadataManager = new MetadataManager(
            connectionPool: null!,
            bootstrapServers: ["localhost:9092"]);
        int first = 0;
        int second = 0;

        metadataManager.AddBrokerCountDiscoveredCallback(count => first = count);
        metadataManager.AddBrokerCountDiscoveredCallback(count => second = count);
        metadataManager.NotifyBrokerCountDiscovered(3);

        await Assert.That(first).IsEqualTo(3);
        await Assert.That(second).IsEqualTo(3);
    }

    [Test]
    public async Task RootClient_CreatedProducer_DisposeRemovesBrokerCountCallback()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        MetadataManager metadataManager = GetField<MetadataManager>(producer, "_metadataManager");

        await Assert.That(metadataManager.BrokerCountDiscoveredCallbackCount).IsEqualTo(1);

        await producer.DisposeAsync();

        await Assert.That(metadataManager.BrokerCountDiscoveredCallbackCount).IsEqualTo(0);
    }

    [Test]
    public async Task RootClient_WithMemoryBudget_UsesIndependentProducerBudget()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder =>
            builder.WithMemoryBudget(768UL * 1024 * 1024));
        await using IKafkaProducer<string, string> first = client.CreateProducer<string, string>().Build();
        await using IKafkaProducer<string, string> second = client.CreateProducer<string, string>().Build();

        RecordAccumulator firstAccumulator = GetField<RecordAccumulator>(first, "_accumulator");
        RecordAccumulator secondAccumulator = GetField<RecordAccumulator>(second, "_accumulator");

        await Assert.That(firstAccumulator.MaxBufferMemory).IsEqualTo(64UL * 1024 * 1024);
        await Assert.That(secondAccumulator.MaxBufferMemory).IsEqualTo(64UL * 1024 * 1024);
    }

    private static T GetField<T>(object instance, string name)
    {
        FieldInfo field = instance.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find {name} on {instance.GetType()}");
        return (T)field.GetValue(instance)!;
    }

    private static bool AcceptCertificate(
        object sender,
        System.Security.Cryptography.X509Certificates.X509Certificate? certificate,
        System.Security.Cryptography.X509Certificates.X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        return sslPolicyErrors == SslPolicyErrors.None;
    }
}
