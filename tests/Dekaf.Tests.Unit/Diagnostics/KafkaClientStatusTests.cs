using System.Diagnostics;
using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Unit.Diagnostics;

[NotInParallel("ActivityListener")]
public sealed class KafkaClientStatusTests
{
    [Test]
    public async Task BuiltInClients_ExposeOptionalStatusCapabilityBeforeInitialization()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await using IKafkaShareConsumer<string, string> shareConsumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("status-share-group")
            .Build();
        await using var admin = new AdminClient(new AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        });

        KafkaClientStatus producerStatus = ((IKafkaClientStatusProvider)producer).GetStatus();
        KafkaClientStatus consumerStatus = ((IKafkaClientStatusProvider)consumer).GetStatus();
        KafkaClientStatus shareStatus = ((IKafkaClientStatusProvider)shareConsumer).GetStatus();
        KafkaClientStatus adminStatus = ((IKafkaClientStatusProvider)admin).GetStatus();

        await Assert.That(producerStatus.Role).IsEqualTo(KafkaClientRole.Producer);
        await Assert.That(producerStatus.ClusterId).IsNull();
        await Assert.That(producerStatus.ClientInstanceId).IsNull();
        await Assert.That(producerStatus.Producer).IsNotNull();
        await Assert.That(producerStatus.Producer!.Value.BufferedBytes).IsEqualTo(0);
        await Assert.That(producerStatus.Producer.Value.BufferCapacityBytes).IsGreaterThan(0UL);
        await Assert.That(consumerStatus.Role).IsEqualTo(KafkaClientRole.Consumer);
        await Assert.That(consumerStatus.ConsumerGroup).IsNotNull();
        await Assert.That(consumerStatus.ConsumerGroup!.HasConsumerGroup).IsFalse();
        await Assert.That(shareStatus.Role).IsEqualTo(KafkaClientRole.ShareConsumer);
        await Assert.That(shareStatus.ConsumerGroup!.HasConsumerGroup).IsTrue();
        await Assert.That(adminStatus.Role).IsEqualTo(KafkaClientRole.Admin);
        await Assert.That(adminStatus.ClusterId).IsNull();
        await Assert.That(adminStatus.ClientInstanceId).IsNull();

        var identities = new IKafkaClientInstanceIdentity[]
        {
            (IKafkaClientInstanceIdentity)producer,
            (IKafkaClientInstanceIdentity)consumer,
            (IKafkaClientInstanceIdentity)shareConsumer,
            admin
        };
        foreach (IKafkaClientInstanceIdentity identity in identities)
        {
            await Assert.That(identity.ClientInstanceId).IsNull();
        }
    }

    [Test]
    public async Task BuiltInClients_ExposeLatestCachedClientInstanceIdentity()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await using IKafkaShareConsumer<string, string> shareConsumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("identity-share-group")
            .Build();
        await using var admin = new AdminClient(new AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"]
        });
        object[] clients = [producer, consumer, shareConsumer, admin];
        Guid[] expectedIds =
        [
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Guid.Parse("33333333-3333-3333-3333-333333333333"),
            Guid.Parse("44444444-4444-4444-4444-444444444444")
        ];

        for (int i = 0; i < clients.Length; i++)
        {
            SetClientInstanceId(clients[i], expectedIds[i]);
            var identity = (IKafkaClientInstanceIdentity)clients[i];
            KafkaClientStatus status = ((IKafkaClientStatusProvider)clients[i]).GetStatus();

            await Assert.That(identity.ClientInstanceId).IsEqualTo(expectedIds[i]);
            await Assert.That(status.ClientInstanceId).IsEqualTo(expectedIds[i]);
        }
    }

    [Test]
    public async Task ClientInstanceIdentity_RemainsAvailableAfterDisposal()
    {
        IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        var clientInstanceId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        SetClientInstanceId(producer, clientInstanceId);

        await producer.DisposeAsync();

        await Assert.That(((IKafkaClientInstanceIdentity)producer).ClientInstanceId)
            .IsEqualTo(clientInstanceId);
        KafkaClientStatus status = ((IKafkaClientStatusProvider)producer).GetStatus();
        await Assert.That(status.ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(status.IsStopped).IsTrue();
    }

    [Test]
    public async Task ConsumerStatus_ManualAssignmentDoesNotReportGroupParticipation()
    {
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "status-consumer",
                GroupId = "configured-but-unused-group"
            },
            Serializers.String,
            Serializers.String);
        consumer.Assign(new TopicPartition("orders", 0));

        ConsumerGroupStatus group = consumer.GetStatus().ConsumerGroup!;

        await Assert.That(group.HasConsumerGroup).IsFalse();
        await Assert.That(group.Assignment).IsEquivalentTo([new TopicPartition("orders", 0)]);
    }

    [Test]
    public async Task ConsumerStatus_TopicFilterReportsGroupParticipation()
    {
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "status-consumer",
                GroupId = "filter-group"
            },
            Serializers.String,
            Serializers.String);
        consumer.Subscribe(static topic => topic.StartsWith("orders-", StringComparison.Ordinal));

        ConsumerGroupStatus group = consumer.GetStatus().ConsumerGroup!;

        await Assert.That(group.HasConsumerGroup).IsTrue();
    }

    [Test]
    public async Task SharedClients_ReportCachedClusterIdentityDuringConcurrentRefreshes()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>("status-group").Build();
        await using IKafkaShareConsumer<string, string> shareConsumer = client.CreateShareConsumer<string, string>("status-share-group").Build();
        await using IAdminClient admin = client.CreateAdminClient().Build();

        MetadataManager metadataManager = GetField<MetadataManager>(producer, "_metadataManager");
        metadataManager.Metadata.Update(CreateMetadata("cluster-status"));
        SetTrustedClusterId(metadataManager, "cluster-status");

        var identities = new IKafkaClientIdentity[]
        {
            (IKafkaClientIdentity)producer,
            (IKafkaClientIdentity)consumer,
            (IKafkaClientIdentity)shareConsumer,
            (IKafkaClientIdentity)admin
        };
        foreach (IKafkaClientIdentity identity in identities)
        {
            await Assert.That(identity.ClusterId).IsEqualTo("cluster-status");
        }

        Task[] readers = Enumerable.Range(0, Environment.ProcessorCount)
            .Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < 1_000; i++)
                {
                    foreach (IKafkaClientIdentity identity in identities.Where(static identity => identity.ClusterId != "cluster-status"))
                    {
                        throw new InvalidOperationException(
                            $"Observed unpublished cluster identity '{identity.ClusterId ?? "<null>"}'.");
                    }
                }
            }))
            .ToArray();
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 1_000; i++)
            {
                metadataManager.Metadata.Update(CreateMetadata("cluster-status"));
            }
        });

        await Task.WhenAll(readers.Append(writer));
    }

    [Test]
    public async Task RejectedMetadataClusterIdentity_IsNeverPublished()
    {
        await using var producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "status-producer"
            },
            Serializers.String,
            Serializers.String);
        MetadataManager metadataManager = GetField<MetadataManager>(producer, "_metadataManager");
        metadataManager.Metadata.Update(CreateMetadata("cluster-a"));
        SetTrustedClusterId(metadataManager, "cluster-a");

        metadataManager.Metadata.Update(new MetadataResponse
        {
            ErrorCode = ErrorCode.RebootstrapRequired,
            ClusterId = "rejected-cluster",
            Brokers = [],
            Topics = []
        });

        await Assert.That(metadataManager.Metadata.ClusterId).IsEqualTo("rejected-cluster");
        await Assert.That(producer.ClusterId).IsEqualTo("cluster-a");
        await Assert.That(producer.GetStatus().ClusterId).IsEqualTo("cluster-a");
    }

    [Test]
    public async Task ProducerAndConsumerActivities_IncludeKnownClusterIdentity()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);

        await using KafkaClient client = Kafka.Connect("localhost:9092");
        await using var producer = (KafkaProducer<string, string>)client.CreateProducer<string, string>().Build();
        await using var consumer = (KafkaConsumer<string, string>)client.CreateConsumer<string, string>("status-group").Build();
        MetadataManager metadataManager = GetField<MetadataManager>(producer, "_metadataManager");
        metadataManager.Metadata.Update(CreateMetadata("cluster-status"));
        SetTrustedClusterId(metadataManager, "cluster-status");

        using Activity? producerActivity = StartProducerActivity(producer);
        using var pending = PendingFetchData.Create("orders", 0, Array.Empty<RecordBatch>());
        using Activity? consumerActivity = StartConsumerActivity(consumer, pending);

        await Assert.That(producerActivity).IsNotNull();
        await Assert.That(producerActivity!.GetTagItem("kafka.cluster.id"))
            .IsEqualTo("cluster-status");
        await Assert.That(consumerActivity).IsNotNull();
        await Assert.That(consumerActivity!.GetTagItem("kafka.cluster.id"))
            .IsEqualTo("cluster-status");
    }

    [Test]
    public async Task ProducerActivity_OmitsUnknownClusterIdentity()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        await using var producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "status-producer"
            },
            Serializers.String,
            Serializers.String);

        using Activity? activity = StartProducerActivity(producer);

        await Assert.That(activity).IsNotNull();
        await Assert.That(activity!.GetTagItem("kafka.cluster.id")).IsNull();
    }

    private static MetadataResponse CreateMetadata(string clusterId)
    {
        return new()
        {
            ClusterId = clusterId,
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }
            ],
            Topics = Array.Empty<TopicMetadata>()
        };
    }

    private static Activity? StartProducerActivity(KafkaProducer<string, string> producer)
    {
        MethodInfo method = typeof(KafkaProducer<string, string>).GetMethod(
            "StartPublishActivity",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        object?[] arguments =
        [
            new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" },
            null
        ];
        return (Activity?)method.Invoke(producer, arguments);
    }

    private static Activity? StartConsumerActivity(
        KafkaConsumer<string, string> consumer,
        PendingFetchData pending)
    {
        // The headers parameter is a ReadOnlySpan, which MethodInfo.Invoke cannot pass.
        return typeof(KafkaConsumer<string, string>)
            .GetMethod("StartConsumeActivity", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<StartConsumeActivityDelegate>(consumer)(pending, [], 42L, false, false);
    }

    private delegate Activity? StartConsumeActivityDelegate(
        PendingFetchData pending,
        ReadOnlySpan<Header> headers,
        long offset,
        bool isTombstone,
        bool isProcessSpan);

    private static T GetField<T>(object instance, string name)
    {
        return (T)instance.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(instance)!;
    }

    private static void SetClientInstanceId(object client, Guid clientInstanceId)
    {
        ClientTelemetryManager telemetryManager = GetField<ClientTelemetryManager>(client, "_telemetryManager");
        typeof(ClientTelemetryManager)
            .GetField("_subscription", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(telemetryManager, new ClientTelemetrySubscription(
                clientInstanceId,
                SubscriptionId: 1,
                CompressionType: 0,
                PushIntervalMs: 60_000,
                TelemetryMaxBytes: 1_024,
                DeltaTemporality: false,
                RequestedMetrics: []));
    }

    private static void SetTrustedClusterId(MetadataManager metadataManager, string clusterId)
    {
        typeof(MetadataManager)
            .GetMethod(
                "UpdateMetadataClusterId",
                BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                [typeof(string)],
                modifiers: null)!
            .Invoke(metadataManager, [clusterId]);
    }
}
