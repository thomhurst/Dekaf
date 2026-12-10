using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Tests.Unit.Diagnostics;

namespace Dekaf.Tests.Unit.Builder;

public sealed class ClientStateListenerBuilderTests
{
    [Test]
    public async Task Builders_WithClientStateListener_SetTheOptionAndAttachItToTheClientsConnections()
    {
        var listener = new RecordingClientStateListener();
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092").WithClientStateListener(listener).Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092").WithGroupId("group")
            .WithClientStateListener(listener).Build();
        await using IKafkaShareConsumer<string, string> share = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092").WithGroupId("group")
            .WithClientStateListener(listener).Build();
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092").WithClientStateListener(listener).Build();

        await Assert.That(GetOptions<ProducerOptions>(producer).ClientStateListener).IsSameReferenceAs(listener);
        await Assert.That(GetOptions<ConsumerOptions>(consumer).ClientStateListener).IsSameReferenceAs(listener);
        await Assert.That(GetOptions<ShareConsumerOptions>(share).ClientStateListener).IsSameReferenceAs(listener);
        await Assert.That(GetOptions<AdminClientOptions>(admin).ClientStateListener).IsSameReferenceAs(listener);
        foreach (object client in new object[] { producer, consumer, share, admin })
        {
            await Assert.That(GetNotifier(client)).IsNotNull();
        }
    }

    [Test]
    public async Task Builders_WithoutClientStateListener_AttachNothing()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092").Build();
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers("localhost:9092").Build();

        await Assert.That(GetOptions<ProducerOptions>(producer).ClientStateListener).IsNull();
        await Assert.That(GetNotifier(producer)).IsNull();
        await Assert.That(GetNotifier(admin)).IsNull();
    }

    [Test]
    public async Task Builders_WithNullClientStateListener_Throw()
    {
        await Assert.That(() => Kafka.CreateProducer<string, string>().WithClientStateListener(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => Kafka.CreateConsumer<string, string>().WithClientStateListener(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => Kafka.CreateShareConsumer<string, string>().WithClientStateListener(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => Kafka.CreateAdminClient().WithClientStateListener(null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task SharedKafkaClientBuilders_RejectAClientStateListener()
    {
        var listener = new RecordingClientStateListener();
        await using KafkaClient client = Kafka.Connect("localhost:9092");

        await Assert.That(() => client.CreateProducer<string, string>().WithClientStateListener(listener))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithClientStateListener(listener))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Timeout(30_000)]
    public async Task Consumer_PrefetchStopsOnAnError_ReportsItOnceAsFatal(CancellationToken cancellationToken)
    {
        var listener = new RecordingClientStateListener();
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientStateListener = listener
            },
            Serializers.String,
            Serializers.String);
        var error = new AuthenticationException(ErrorCode.SaslAuthenticationFailed, "bad credentials");

        consumer.CompletePrefetch(error);

        await Assert.That(await listener.TakeAsync(1, cancellationToken)).IsEquivalentTo(["fatal"]);
        await Assert.That(listener.FatalErrors.Single()).IsSameReferenceAs(error);
        await Assert.That(error.IsFatal).IsTrue();
    }

    [Test]
    public async Task Consumer_PrefetchStopsWithoutAnError_ReportsNothing()
    {
        var listener = new RecordingClientStateListener();
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientStateListener = listener
            },
            Serializers.String,
            Serializers.String);

        consumer.CompletePrefetch(null);
        await consumer.DisposeAsync();

        await Assert.That(listener.Drain()).IsEmpty();
    }

    private static TOptions GetOptions<TOptions>(object client)
    {
        FieldInfo field = client.GetType().GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find _options on {client.GetType()}");
        return (TOptions)field.GetValue(client)!;
    }

    private static ClientStateNotifier? GetNotifier(object client)
    {
        FieldInfo poolField = client.GetType().GetField("_connectionPool", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find _connectionPool on {client.GetType()}");
        FieldInfo notifierField = typeof(ConnectionPool).GetField("_clientStateNotifier", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (ClientStateNotifier?)notifierField.GetValue(poolField.GetValue(client));
    }
}
