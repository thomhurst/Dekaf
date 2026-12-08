using System.Net.Security;
using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Security.Sasl;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Builder;

public sealed class ConnectionBuilderOptionsTests
{
    [Test]
    public async Task Builders_WithScramIterationLimit_ConfigureEveryConnectionPool()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092").WithSaslScramMaxIterations(8192).Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092").WithGroupId("group")
            .WithSaslScramMaxIterations(8192).Build();
        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> share = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092").WithGroupId("group")
            .WithSaslScramMaxIterations(8192).Build();
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092").WithSaslScramMaxIterations(8192).Build();
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder.WithSaslScramMaxIterations(8192));
        await using IKafkaProducer<string, string> sharedProducer = client.CreateProducer<string, string>().Build();

        foreach (object instance in new object[] { producer, consumer, share, admin, sharedProducer })
        {
            await Assert.That(GetConnectionOptions(instance).SaslScramMaxIterations).IsEqualTo(8192);
        }

        await Assert.That(() => client.CreateProducer<string, string>().WithSaslScramMaxIterations(4096))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithSaslScramMaxIterations(4096))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task Builders_WithInvalidScramIterationLimit_RejectImmediately(int limit)
    {
        await Assert.That(() => Kafka.CreateProducer<string, string>().WithSaslScramMaxIterations(limit))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Kafka.CreateConsumer<string, string>().WithSaslScramMaxIterations(limit))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>().WithSaslScramMaxIterations(limit))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Kafka.CreateAdminClient().WithSaslScramMaxIterations(limit))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new KafkaClientBuilder().WithSaslScramMaxIterations(limit))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task ShareConsumer_WithConnectionsPerBroker_LessThan1_Throws(int connectionsPerBroker)
    {
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>().WithConnectionsPerBroker(connectionsPerBroker))
            .Throws<ArgumentOutOfRangeException>()
            .WithParameterName("connectionsPerBroker");
    }

    [Test]
    public async Task ShareConsumer_WithNegativeSocketBufferBytes_Throws()
    {
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>().WithSocketSendBufferBytes(-1))
            .Throws<ArgumentOutOfRangeException>()
            .WithParameterName("bytes");
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>().WithSocketReceiveBufferBytes(-1))
            .Throws<ArgumentOutOfRangeException>()
            .WithParameterName("bytes");
    }

    [Test]
    public async Task ShareConsumer_ConnectionSettingsAtMinimum_AreApplied()
    {
        // Start from other values so that the zero buffer sizes are not just the defaults.
        Dekaf.ShareConsumer.ShareConsumerOptions options = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group")
            .WithSocketSendBufferBytes(4096)
            .WithSocketReceiveBufferBytes(4096)
            .WithConnectionsPerBroker(1)
            .WithSocketSendBufferBytes(0)
            .WithSocketReceiveBufferBytes(0)
            .BuildOptions();

        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(1);
        await Assert.That(options.SocketSendBufferBytes).IsEqualTo(0);
        await Assert.That(options.SocketReceiveBufferBytes).IsEqualTo(0);
    }

    [Test]
    public async Task Options_ScramIterationLimit_DefaultsToOneMillionAndRejectsZero()
    {
        object[] defaults =
        [
            new ProducerOptions { BootstrapServers = ["localhost:9092"] },
            new ConsumerOptions { BootstrapServers = ["localhost:9092"] },
            new Dekaf.ShareConsumer.ShareConsumerOptions { BootstrapServers = ["localhost:9092"], GroupId = "group" },
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            new ConnectionOptions()
        ];
        foreach (object options in defaults)
        {
            PropertyInfo property = options.GetType().GetProperty("SaslScramMaxIterations")!;
            await Assert.That((int)property.GetValue(options)!).IsEqualTo(1_000_000);
            // Reflection is needed to exercise the same init-only option contract across all types.
            await Assert.That(() => property.SetValue(options, 0)).Throws<TargetInvocationException>()
                .WithInnerException<ArgumentOutOfRangeException>();
        }
    }

    [Test]
    public async Task ProducerBuilder_WithConnectionOptions_ConfiguresConnectionPool()
    {
        RemoteCertificateValidationCallback callback = (_, _, _, errors) => errors == SslPolicyErrors.None;

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithConnectionTimeout(TimeSpan.FromSeconds(7))
            .WithTcpKeepAlive(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(3), retryCount: 4)
            .WithRemoteCertificateValidationCallback(callback)
            .Build();

        ConnectionOptions options = GetConnectionOptions(producer);

        await AssertConnectionOptions(options, callback, keepAliveEnabled: true);
    }

    [Test]
    public async Task ConsumerBuilder_WithConnectionOptions_ConfiguresConnectionPool()
    {
        RemoteCertificateValidationCallback callback = (_, _, _, errors) => errors == SslPolicyErrors.None;

        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group")
            .WithConnectionTimeout(TimeSpan.FromSeconds(7))
            .WithTcpKeepAlive(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(3), retryCount: 4)
            .WithRemoteCertificateValidationCallback(callback)
            .Build();

        ConnectionOptions options = GetConnectionOptions(consumer);

        await AssertConnectionOptions(options, callback, keepAliveEnabled: true);
    }

    [Test]
    public async Task AdminClientBuilder_WithConnectionOptions_ConfiguresConnectionPool()
    {
        RemoteCertificateValidationCallback callback = (_, _, _, errors) => errors == SslPolicyErrors.None;

        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithConnectionTimeout(TimeSpan.FromSeconds(7))
            .WithTcpKeepAlive(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(3), retryCount: 4)
            .WithRemoteCertificateValidationCallback(callback)
            .Build();

        ConnectionOptions options = GetConnectionOptions(admin);

        await AssertConnectionOptions(options, callback, keepAliveEnabled: true);
    }

    [Test]
    public async Task KafkaClientBuilder_WithConnectionOptions_ConfiguresSharedConnectionPool()
    {
        RemoteCertificateValidationCallback callback = (_, _, _, errors) => errors == SslPolicyErrors.None;

        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithConnectionTimeout(TimeSpan.FromSeconds(7))
            .WithTcpKeepAlive(TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(3), retryCount: 4)
            .WithRemoteCertificateValidationCallback(callback));
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();

        ConnectionOptions options = GetConnectionOptions(producer);

        await AssertConnectionOptions(options, callback, keepAliveEnabled: true);
    }

    [Test]
    public async Task Builders_WithOnlyReconnectBackoff_UseFixedBackoff()
    {
        var expected = TimeSpan.FromMilliseconds(123);

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithReconnectBackoff(expected)
            .Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("consumer-group")
            .WithReconnectBackoff(expected)
            .Build();
        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> shareConsumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("share-group")
            .WithReconnectBackoff(expected)
            .Build();
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092")
            .WithReconnectBackoff(expected)
            .Build();
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithReconnectBackoff(expected));
        await using IKafkaProducer<string, string> clientProducer = client.CreateProducer<string, string>().Build();

        await AssertFixedReconnectBackoff(GetConnectionOptions(producer), expected);
        await AssertFixedReconnectBackoff(GetConnectionOptions(consumer), expected);
        await AssertFixedReconnectBackoff(GetConnectionOptions(shareConsumer), expected);
        await AssertFixedReconnectBackoff(GetConnectionOptions(admin), expected);
        await AssertFixedReconnectBackoff(GetConnectionOptions(clientProducer), expected);
    }

    [Test]
    public async Task Builders_WithConnectionTimeoutMax_ConfigureAdaptiveRange()
    {
        var initial = TimeSpan.FromSeconds(7);
        var maximum = TimeSpan.FromSeconds(21);

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithConnectionTimeout(initial)
            .WithConnectionTimeoutMax(maximum)
            .Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("consumer-group")
            .WithConnectionTimeout(initial)
            .WithConnectionTimeoutMax(maximum)
            .Build();
        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> shareConsumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("share-group")
            .WithConnectionTimeout(initial)
            .WithConnectionTimeoutMax(maximum)
            .Build();
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092")
            .WithConnectionTimeout(initial)
            .WithConnectionTimeoutMax(maximum)
            .Build();
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithConnectionTimeout(initial)
            .WithConnectionTimeoutMax(maximum));
        await using IKafkaProducer<string, string> clientProducer = client.CreateProducer<string, string>().Build();

        foreach (ConnectionOptions options in new[]
                 {
                     GetConnectionOptions(producer),
                     GetConnectionOptions(consumer),
                     GetConnectionOptions(shareConsumer),
                     GetConnectionOptions(admin),
                     GetConnectionOptions(clientProducer)
                 })
        {
            await Assert.That(options.ConnectionTimeout).IsEqualTo(initial);
            await Assert.That(options.ConnectionTimeoutMax).IsEqualTo(maximum);
        }
    }

    [Test]
    public async Task DirectClientOptions_WithOnlyReconnectBackoff_UseFixedBackoff()
    {
        var expected = TimeSpan.FromMilliseconds(123);

        await using var producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ReconnectBackoffMs = 123
            },
            Serializers.String,
            Serializers.String);
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "consumer-group",
                ReconnectBackoffMs = 123
            },
            Serializers.String,
            Serializers.String);
        await using var admin = new AdminClient(new AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"],
            ReconnectBackoffMs = 123
        });

        await AssertFixedReconnectBackoff(GetConnectionOptions(producer), expected);
        await AssertFixedReconnectBackoff(GetConnectionOptions(consumer), expected);
        await AssertFixedReconnectBackoff(GetConnectionOptions(admin), expected);
    }

    [Test]
    public async Task ProducerBuilder_WithBothReconnectBackoffs_PreservesExponentialRange()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithReconnectBackoff(TimeSpan.FromMilliseconds(123))
            .WithReconnectBackoffMax(TimeSpan.FromMilliseconds(456))
            .Build();

        ConnectionOptions options = GetConnectionOptions(producer);

        await Assert.That(options.ReconnectBackoff).IsEqualTo(TimeSpan.FromMilliseconds(123));
        await Assert.That(options.ReconnectBackoffMax).IsEqualTo(TimeSpan.FromMilliseconds(456));
    }

    [Test]
    public async Task Builders_WithRetryBackoff_PreserveCommonSettings()
    {
        var initial = TimeSpan.FromMilliseconds(123);
        var maximum = TimeSpan.FromMilliseconds(456);

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRetryBackoff(initial)
            .WithRetryBackoffMax(maximum)
            .Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("consumer-group")
            .WithRetryBackoff(initial)
            .WithRetryBackoffMax(maximum)
            .Build();
        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> shareConsumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("share-group")
            .WithRetryBackoff(initial)
            .WithRetryBackoffMax(maximum)
            .Build();
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092")
            .WithRetryBackoff(initial)
            .WithRetryBackoffMax(maximum)
            .Build();

        await AssertRetryBackoff(GetPrivateOptions<ProducerOptions>(producer));
        await AssertRetryBackoff(GetPrivateOptions<ConsumerOptions>(consumer));
        await AssertRetryBackoff(GetPrivateOptions<Dekaf.ShareConsumer.ShareConsumerOptions>(shareConsumer));
        await AssertRetryBackoff(GetPrivateOptions<AdminClientOptions>(admin));
    }

    [Test]
    [Arguments(-1L)]
    [Arguments((long)int.MaxValue * TimeSpan.TicksPerMillisecond + 1)]
    public async Task Builders_WithMetadataRecoveryRebootstrapTrigger_RejectOutOfRangeTicks(long ticks)
    {
        var trigger = TimeSpan.FromTicks(ticks);

        await Assert.That(() => Kafka.CreateProducer<string, string>().WithMetadataRecoveryRebootstrapTrigger(trigger))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Kafka.CreateConsumer<string, string>().WithMetadataRecoveryRebootstrapTrigger(trigger))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Kafka.CreateAdminClient().WithMetadataRecoveryRebootstrapTrigger(trigger))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new KafkaClientBuilder().WithMetadataRecoveryRebootstrapTrigger(trigger))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(int.MaxValue)]
    public async Task Builders_WithMetadataRecoveryRebootstrapTrigger_AcceptRangeEndpoints(int milliseconds)
    {
        var trigger = TimeSpan.FromMilliseconds(milliseconds);
        ProducerBuilder<string, string> producer = Kafka.CreateProducer<string, string>();
        ConsumerBuilder<string, string> consumer = Kafka.CreateConsumer<string, string>();
        AdminClientBuilder admin = Kafka.CreateAdminClient();
        var client = new KafkaClientBuilder();

        await Assert.That(producer.WithMetadataRecoveryRebootstrapTrigger(trigger)).IsSameReferenceAs(producer);
        await Assert.That(consumer.WithMetadataRecoveryRebootstrapTrigger(trigger)).IsSameReferenceAs(consumer);
        await Assert.That(admin.WithMetadataRecoveryRebootstrapTrigger(trigger)).IsSameReferenceAs(admin);
        await Assert.That(client.WithMetadataRecoveryRebootstrapTrigger(trigger)).IsSameReferenceAs(client);
    }

    [Test]
    public async Task Builders_WithBootstrapResolveTimeout_PreserveCommonSetting()
    {
        var timeout = TimeSpan.FromSeconds(7);

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithBootstrapResolveTimeout(timeout)
            .Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("consumer-group")
            .WithBootstrapResolveTimeout(timeout)
            .Build();
        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> shareConsumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("share-group")
            .WithBootstrapResolveTimeout(timeout)
            .Build();
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092")
            .WithBootstrapResolveTimeout(timeout)
            .Build();
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder
            .WithBootstrapResolveTimeout(timeout));
        await using IKafkaProducer<string, string> clientProducer = client.CreateProducer<string, string>().Build();

        await AssertBootstrapResolveTimeout(GetPrivateOptions<ProducerOptions>(producer), 7000);
        await AssertBootstrapResolveTimeout(GetPrivateOptions<ConsumerOptions>(consumer), 7000);
        await AssertBootstrapResolveTimeout(GetPrivateOptions<Dekaf.ShareConsumer.ShareConsumerOptions>(shareConsumer), 7000);
        await AssertBootstrapResolveTimeout(GetPrivateOptions<AdminClientOptions>(admin), 7000);
        await AssertBootstrapResolveTimeout(GetPrivateOptions<ProducerOptions>(clientProducer), 7000);
    }

    [Test]
    public async Task ClientOptions_BootstrapResolveTimeout_DefaultsTo120000()
    {
        await AssertBootstrapResolveTimeout(new ProducerOptions { BootstrapServers = ["localhost:9092"] }, 120000);
        await AssertBootstrapResolveTimeout(new ConsumerOptions { BootstrapServers = ["localhost:9092"] }, 120000);
        await AssertBootstrapResolveTimeout(
            new Dekaf.ShareConsumer.ShareConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "share-group"
            },
            120000);
        await AssertBootstrapResolveTimeout(new AdminClientOptions { BootstrapServers = ["localhost:9092"] }, 120000);
    }

    [Test]
    public async Task BuilderConnectionOptions_CanDisableTcpKeepAlive()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTcpKeepAlive(false)
            .Build();

        ConnectionOptions options = GetConnectionOptions(producer);

        await Assert.That(options.EnableTcpKeepAlive).IsFalse();
    }

    [Test]
    public async Task BuilderConnectionOptions_ValidateInputs()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithConnectionTimeout(TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithConnectionTimeoutMax(TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder
                .WithBootstrapServers("localhost:9092")
                .WithConnectionTimeout(TimeSpan.FromSeconds(2))
                .WithConnectionTimeoutMax(TimeSpan.FromSeconds(1))
                .Build())
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithTcpKeepAlive(TimeSpan.Zero, TimeSpan.FromSeconds(1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithTcpKeepAlive(TimeSpan.FromSeconds(1), TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithTcpKeepAlive(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), retryCount: 0))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithRemoteCertificateValidationCallback(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => builder.WithBootstrapResolveTimeout(TimeSpan.FromMilliseconds(-1)))
            .Throws<ArgumentOutOfRangeException>();
    }

    private static async Task AssertConnectionOptions(
        ConnectionOptions options,
        RemoteCertificateValidationCallback callback,
        bool keepAliveEnabled)
    {
        await Assert.That(options.UseTls).IsTrue();
        await Assert.That((object?)options.RemoteCertificateValidationCallback).IsSameReferenceAs(callback);
        await Assert.That(options.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(7));
        await Assert.That(options.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(7));
        await Assert.That(options.EnableTcpKeepAlive).IsEqualTo(keepAliveEnabled);
        await Assert.That(options.TcpKeepAliveTime).IsEqualTo(TimeSpan.FromSeconds(11));
        await Assert.That(options.TcpKeepAliveInterval).IsEqualTo(TimeSpan.FromSeconds(3));
        await Assert.That(options.TcpKeepAliveRetryCount).IsEqualTo(4);
    }

    private static async Task AssertFixedReconnectBackoff(ConnectionOptions options, TimeSpan expected)
    {
        await Assert.That(options.ReconnectBackoff).IsEqualTo(expected);
        await Assert.That(options.ReconnectBackoffMax).IsEqualTo(expected);
    }

    [Test]
    public async Task ShareConsumer_WithOAuthBearer_AfterTokenProvider_UsesConfig()
    {
        OAuthBearerConfig config = CreateOAuthBearerConfig();

        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> consumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group")
            .WithOAuthBearerTokenProvider(GetUnusedOAuthTokenAsync)
            .WithOAuthBearer(config)
            .Build();

        Dekaf.ShareConsumer.ShareConsumerOptions options = GetPrivateOptions<Dekaf.ShareConsumer.ShareConsumerOptions>(consumer);
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.OAuthBearer);
        await Assert.That(options.OAuthBearerConfig).IsSameReferenceAs(config);
        object? configuredProvider = options.OAuthBearerTokenProvider;
        await Assert.That(configuredProvider).IsNull();
    }

    [Test]
    public async Task ShareConsumer_WithOAuthBearerTokenProvider_AfterConfig_UsesTokenProvider()
    {
        Func<CancellationToken, ValueTask<OAuthBearerToken>> provider = GetUnusedOAuthTokenAsync;

        await using Dekaf.ShareConsumer.IKafkaShareConsumer<string, string> consumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group")
            .WithOAuthBearer(CreateOAuthBearerConfig())
            .WithOAuthBearerTokenProvider(provider)
            .Build();

        Dekaf.ShareConsumer.ShareConsumerOptions options = GetPrivateOptions<Dekaf.ShareConsumer.ShareConsumerOptions>(consumer);
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.OAuthBearer);
        object? configuredProvider = options.OAuthBearerTokenProvider;
        await Assert.That(configuredProvider).IsSameReferenceAs(provider);
        await Assert.That(options.OAuthBearerConfig).IsNull();
    }

    [Test]
    public async Task ShareConsumer_WithOAuthBearer_NullConfig_Throws()
    {
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>().WithOAuthBearer(null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task ShareConsumer_WithOAuthBearerTokenProvider_NullProvider_Throws()
    {
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>().WithOAuthBearerTokenProvider(null!))
            .Throws<ArgumentNullException>();
    }

    private static OAuthBearerConfig CreateOAuthBearerConfig()
    {
        return new()
        {
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = "client"
        };
    }

    private static ValueTask<OAuthBearerToken> GetUnusedOAuthTokenAsync(CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("The builder must not request a token.");
    }

    private static ConnectionOptions GetConnectionOptions(object client)
    {
        FieldInfo poolField = client.GetType().GetField("_connectionPool", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find _connectionPool on {client.GetType()}");

        return ((ConnectionPool)poolField.GetValue(client)!).EffectiveConnectionOptions;
    }

    private static TOptions GetPrivateOptions<TOptions>(object client)
    {
        FieldInfo optionsField = client.GetType().GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find _options on {client.GetType()}");
        return (TOptions)optionsField.GetValue(client)!;
    }

    private static async Task AssertRetryBackoff(object options)
    {
        Type optionsType = options.GetType();
        int initial = (int)optionsType.GetProperty("RetryBackoffMs")!.GetValue(options)!;
        int maximum = (int)optionsType.GetProperty("RetryBackoffMaxMs")!.GetValue(options)!;
        await Assert.That(initial).IsEqualTo(123);
        await Assert.That(maximum).IsEqualTo(456);
    }

    private static async Task AssertBootstrapResolveTimeout(object options, int expected)
    {
        int value = (int)options.GetType().GetProperty("BootstrapResolveTimeoutMs")!.GetValue(options)!;
        await Assert.That(value).IsEqualTo(expected);
    }
}
