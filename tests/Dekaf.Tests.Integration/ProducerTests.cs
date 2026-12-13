using System.Buffers;
using System.Diagnostics;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for the Kafka producer.
/// </summary>
[Category("Producer")]
public class ProducerTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task StandaloneProducer_DiscoversTopicsOnFirstProduce(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var refreshedTopicCounts = new System.Collections.Concurrent.ConcurrentQueue<int>();
        using var logs = new CapturingLoggerProvider(entry =>
        {
            if (entry.CategoryName == typeof(Dekaf.Metadata.MetadataManager).FullName
                && entry.TryGetProperty("TopicCount", out int count))
            {
                refreshedTopicCounts.Enqueue(count);
            }
        });
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
            builder.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken);

        await Assert.That(refreshedTopicCounts.ToArray()).IsEquivalentTo([0], EqualityComparer<int>.Default);

        RecordMetadata delivered = await producer.ProduceAsync(topic, "key", "value", cancellationToken);

        await Assert.That(delivered.Topic).IsEqualTo(topic);
        await Assert.That(delivered.Offset).IsGreaterThanOrEqualTo(0);
        await Assert.That(refreshedTopicCounts.ToArray()).Contains(1);
    }

    [Test]
    public async Task ProduceAsync_MissingPartition_FailsAtDeliveryTimeout(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        var deliveryTimeout = TimeSpan.FromSeconds(6);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithRequestTimeout(TimeSpan.FromSeconds(5))
            .WithDeliveryTimeout(deliveryTimeout)
            .BuildAsync(cancellationToken);

        long start = Stopwatch.GetTimestamp();
        KafkaTimeoutException? failure = await Assert.ThrowsAsync<KafkaTimeoutException>(
            async () => await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = "value",
                Partition = 7
            }, cancellationToken));
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);

        await Assert.That(failure!.Message).Contains($"partition 7 of topic '{topic}' does not exist");
        await Assert.That(elapsed).IsGreaterThanOrEqualTo(deliveryTimeout - TimeSpan.FromMilliseconds(100));
        await Assert.That(elapsed).IsLessThan(deliveryTimeout * 2);

        // The failed record must not affect the partitions that exist.
        RecordMetadata delivered = await producer.ProduceAsync(topic, "key", "value", cancellationToken);
        await Assert.That(delivered.Partition).IsEqualTo(0);
    }

    [Test]
    public async Task ProduceAsync_PartitionAddedWhileRecordWaits_DeliversRecord(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
        await using Admin.IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .Build();
        await producer.ProduceAsync(topic, "key", "value", cancellationToken);

        Task<RecordMetadata> waiting = producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Partition = 1
        }, cancellationToken).AsTask();
        await Assert.That(waiting.IsCompleted).IsFalse();

        await admin.CreatePartitionsAsync(
            new Dictionary<string, int> { [topic] = 2 }, cancellationToken: cancellationToken);

        RecordMetadata delivered = await waiting.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        await Assert.That(delivered.Partition).IsEqualTo(1);
        await Assert.That(delivered.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task ProduceAsync_ReusesRetiredPartitionsInOrder(CancellationToken cancellationToken)
    {
        string[] topics =
        [
            await KafkaContainer.CreateTestTopicAsync(partitions: 1),
            await KafkaContainer.CreateTestTopicAsync(partitions: 1),
        ];
        await using var producer = (KafkaProducer<string, string>)await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
        foreach (string topic in topics)
        {
            RecordMetadata delivery = await producer.ProduceAsync(topic, "key", "first", cancellationToken);
            await Assert.That(delivery.Offset).IsEqualTo(0);
        }

        await producer.FlushAsync(cancellationToken);
        RecordAccumulator accumulator = producer.RecordAccumulator;
        // Delivery may resume the caller before the sender releases its final mute.
        await WaitForConditionAsync(async () =>
        {
            await accumulator.SweepIdlePartitionDequesAsync(cancellationToken);
            return accumulator.PartitionDequeCountForTest;
        }, count => count == 0, initialDelayMs: 10, description: "drained partition queues to retire");

        foreach (string topic in topics)
        {
            RecordMetadata delivery = await producer.ProduceAsync(topic, "key", "second", cancellationToken);
            await Assert.That(delivery.Offset).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IdleMetadata_PendingBatchRetainsRouteAndConcurrentSendsRediscoverIt(
        bool shared, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string[] servers = KafkaContainer.BootstrapServers.Split(',');
        await using var pool = new ConnectionPool("idle-producer", new ConnectionOptions());
        await using var metadata = new MetadataManager(pool, servers, new MetadataOptions { EnableBackgroundRefresh = false })
        {
            ProducerTopicIdleMs = shared ? null : 10,
            SharedTopics = shared ? new SharedTopicInterests() : null
        };
        await using var producer = new KafkaProducer<string, string>(new ProducerOptions
        {
            BootstrapServers = servers,
            MetadataMaxIdleMs = 10,
            LingerMs = 0
        }, Serializers.String, Serializers.String, pool, metadata, DekafMemoryBudget.Global);
        await producer.InitializeAsync(cancellationToken);
        await producer.GetPartitionsForAsync(topic, cancellationToken);
        var partition = new TopicPartition(topic, 0);
        producer.RecordAccumulator.MutePartition(partition);
        try
        {
            await producer.FireAsync(topic, "key", "pending");
            if (shared)
            {
                // An all-topics response omits the queued topic before its next scoped refresh.
                metadata.Metadata.Update(new MetadataResponse
                {
                    Brokers = metadata.Metadata.GetBrokers().Select(broker =>
                        new BrokerMetadata { NodeId = broker.NodeId, Host = broker.Host, Port = broker.Port }).ToArray(),
                    Topics = []
                });
            }

            // Cross the idle interval with one undelivered record. Only this test drives refreshes.
            await Task.Delay(50, cancellationToken);
            await metadata.RefreshMetadataAsync(cancellationToken);
            await Assert.That(metadata.Metadata.GetTopic(topic)).IsNotNull();
        }
        finally
        {
            producer.RecordAccumulator.UnmutePartition(partition);
        }

        await producer.FlushAsync(cancellationToken);
        await Task.Delay(50, cancellationToken);
        await metadata.RefreshMetadataAsync(cancellationToken);
        await Assert.That(metadata.Metadata.GetTopic(topic)).IsNull();

        Task<RecordMetadata>[] sends = Enumerable.Range(0, 8)
            .Select(i => producer.ProduceAsync(topic, "key", i.ToString(), cancellationToken).AsTask())
            .ToArray();
        RecordMetadata[] deliveries = await Task.WhenAll(sends);
        await Assert.That(deliveries.Select(static delivery => delivery.Offset)).IsEquivalentTo(
            Enumerable.Range(1, sends.Length).Select(static i => (long)i), EqualityComparer<long>.Default);
    }

    [Test]
    public async Task IdleMetadata_SendFinishesWhenTopicExpiresDuringSerialization(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        var serializer = new PausedSerializer();
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var logs = new CapturingLoggerProvider(entry =>
        {
            if (serializer.Entered.Task.IsCompleted && entry.CategoryName == typeof(MetadataManager).FullName
                && entry.TryGetProperty("TopicCount", out int count) && count == 0)
            {
                expired.TrySetResult();
            }
        });
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
            builder.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithMetadataMaxAge(TimeSpan.FromMilliseconds(100))
            .WithMetadataMaxIdle(TimeSpan.FromMilliseconds(30))
            .WithValueSerializer(serializer)
            .WithLoggerFactory(loggerFactory)
            .BuildAsync(cancellationToken);
        Task<RecordMetadata> send = producer.ProduceAsync(topic, "key", "value", cancellationToken).AsTask();
        try
        {
            await serializer.Entered.Task.WaitAsync(cancellationToken);
            await expired.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
        finally
        {
            serializer.Release.TrySetResult();
        }

        await Assert.That((await send).Offset).IsEqualTo(0);
    }

    private sealed class PausedSerializer : IAsyncSerializer<string>
    {
        public TaskCompletionSource Entered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask SerializeAsync(string value, IBufferWriter<byte> destination,
            SerializationContext context, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ProduceAsync_DuringFirstLookup_KeepsOrderAcrossCancellation(
        int cancelledIndex, CancellationToken cancellationToken)
    {
        string topic = $"cold-produce-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoCreateTopics(false)
            .BuildAsync(cancellationToken);

        // Hold discovery open until every send has started and one caller has left.
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sends = new Task<RecordMetadata>[32];
        for (int i = 0; i < sends.Length; i++)
        {
            sends[i] = producer.ProduceAsync(topic, "key", "value",
                i == cancelledIndex ? cancelled.Token : cancellationToken).AsTask();
        }

        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await sends[cancelledIndex]);
        await KafkaContainer.CreateTopicAsync(topic, partitions: 1);

        long expectedOffset = 0;
        for (int i = 0; i < sends.Length; i++)
        {
            if (i != cancelledIndex)
            {
                RecordMetadata delivery = await sends[i];
                await Assert.That(delivery.Offset).IsEqualTo(expectedOffset++);
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_CancelDuringSerialization_DoesNotAppend(
        bool warmTopic, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(new CancellingSerializer(cancelled))
            .BuildAsync(cancellationToken);

        if (warmTopic)
        {
            await producer.GetPartitionsForAsync(topic, cancellationToken);
        }

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await producer.ProduceAsync(topic, "key", "cancel", cancelled.Token));
        RecordMetadata delivered = await producer.ProduceAsync(topic, "key", "survivor", cancellationToken);

        await Assert.That(delivered.Offset).IsEqualTo(0);
    }

    private sealed class CancellingSerializer(CancellationTokenSource cancellation) : ISerializer<string>
    {
        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            Serializers.String.Serialize(value, ref destination, context);
            if (value == "cancel")
            {
                cancellation.Cancel();
            }
        }
    }

    [Test]
    public async Task GetPartitionsForAsync_ReturnsBrokerMetadata()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-partition-metadata")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        IReadOnlyList<ProducerPartitionMetadata> partitions = await producer.GetPartitionsForAsync(topic);

        await Assert.That(partitions.Count).IsEqualTo(3);
        await Assert.That(partitions.Select(static partition => partition.TopicPartition.Partition))
            .IsEquivalentTo([0, 1, 2], EqualityComparer<int>.Default);
        await Assert.That(partitions.All(partition => partition.TopicPartition.Topic == topic)).IsTrue();
        await Assert.That(partitions.All(static partition => partition.LeaderId >= 0)).IsTrue();
        await Assert.That(partitions.All(static partition => partition.ReplicaIds.Count > 0)).IsTrue();
        await Assert.That(partitions.All(static partition => partition.InSyncReplicaIds.Count > 0)).IsTrue();
    }

    [Test]
    public async Task GetPartitionsForAsync_UnknownTopicDoesNotCreateTopic()
    {
        string topic = $"missing-partition-metadata-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-partition-metadata-missing")
            // Also bounds InitProducerId in BuildAsync, which a busy broker can answer late.
            .WithMaxBlock(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await Assert.That(async () => await producer.GetPartitionsForAsync(topic))
            .Throws<KafkaTimeoutException>();

        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        IReadOnlyList<TopicListing> topics = await admin.ListTopicsAsync();

        await Assert.That(topics.Select(static listing => listing.Name)).DoesNotContain(topic);
    }

    [Test]
    public async Task Producer_SchemePrefixedBootstrapServer_ProducesSuccessfully()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(KafkaContainer.BootstrapServers);
        string bootstrapServer = $"PLAINTEXT://{endpoint.Normalized}/";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(bootstrapServer)
            .WithClientId("test-producer-scheme-prefixed-bootstrap")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(topic, "key", "value");

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_MultiTopicProduce_UsesNegotiatedTopicEncoding()
    {
        string firstTopic = await KafkaContainer.CreateTestTopicAsync();
        string secondTopic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-multi-topic-ids")
            .WithLinger(TimeSpan.FromMilliseconds(10))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        Task<RecordMetadata>[] produceTasks = Enumerable.Range(0, 32)
            .SelectMany(index => new[]
            {
                producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = firstTopic,
                    Key = $"first-{index}",
                    Value = index.ToString()
                }, CancellationToken.None).AsTask(),
                producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = secondTopic,
                    Key = $"second-{index}",
                    Value = index.ToString()
                }, CancellationToken.None).AsTask()
            })
            .ToArray();

        RecordMetadata[] results = await Task.WhenAll(produceTasks).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(results.Count(result => result.Topic == firstTopic)).IsEqualTo(32);
        await Assert.That(results.Count(result => result.Topic == secondTopic)).IsEqualTo(32);
        await Assert.That(results.All(static result => result.Offset >= 0)).IsTrue();
    }

    [Test]
    public async Task Producer_WithIncrementalBatchMemory_ProducesAcrossChunkBoundaries()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, byte[]> producer = await Kafka.CreateProducer<string, byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-incremental-memory")
            .WithBatchSize(256 * 1024)
            .WithLinger(TimeSpan.FromMilliseconds(100))
            .WithBufferMemoryAllocationStrategy(BufferMemoryAllocationStrategy.Incremental)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var produces = new Task<RecordMetadata>[64];
        for (int i = 0; i < produces.Length; i++)
        {
            produces[i] = producer.ProduceAsync(new ProducerMessage<string, byte[]>
            {
                Topic = topic,
                Key = "shared-key",
                Value = new byte[1024]
            }, CancellationToken.None).AsTask();
        }

        RecordMetadata[] results = await Task.WhenAll(produces).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(results.Length).IsEqualTo(produces.Length);
        await Assert.That(results.All(static result => result.Offset >= 0)).IsTrue();
    }

    [Test]
    public async Task Producer_ProduceWithAcksAll_SuccessfullyProduces()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-acks-all")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_ProduceWithAcksOne_SuccessfullyProduces()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-acks-one")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    [Timeout(60_000)]
    public async Task Producer_ReusedBuilder_PreservesLeaderAcksAfterDisablingIdempotence(
        CancellationToken cancellationToken)
    {
        string topic = $"test-builder-acks-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        await admin.CreateTopicsAsync([
            new NewTopic
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string> { ["min.insync.replicas"] = "2" }
            }
        ], cancellationToken: cancellationToken);

        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAcks(Acks.Leader)
            .WithRequestTimeout(TimeSpan.FromSeconds(2))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory());

        // The first build uses Acks.All for idempotence without changing the requested Acks.Leader.
        await using IKafkaProducer<string, string> idempotent = builder.Build();
        await using IKafkaProducer<string, string> producer = await builder.WithIdempotence(false).BuildAsync(cancellationToken);

        // Acks.All would fail: this topic requires two replicas but has only one.
        RecordMetadata metadata = await producer.ProduceAsync(topic, "key", "value", cancellationToken);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    // Asserts the process-wide pipelined-response pool count, which every producer rents from.
    [Test, NotInParallel]
    [Timeout(60_000)]
    public async Task Producer_AcknowledgedResponses_ReleasePooledOwnership(
        CancellationToken cancellationToken)
    {
        int baseline = KafkaConnection.GetPipelinedResponsePoolCount<
            ProduceRequest,
            ProduceResponse>();
        int expectedAfterReturn = Math.Max(1, baseline);
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-response-ownership")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        for (int wave = 0; wave < 2; wave++)
        {
            var produces = new Task<RecordMetadata>[32];
            for (int i = 0; i < produces.Length; i++)
            {
                produces[i] = producer.ProduceAsync(
                    topic,
                    $"key-{wave}-{i}",
                    $"value-{wave}-{i}",
                    cancellationToken).AsTask();
            }

            RecordMetadata[] results = await Task.WhenAll(produces)
                .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            await Assert.That(results.All(static result => result.Offset >= 0)).IsTrue();
            await WaitForConditionAsync(
                () => KafkaConnection.GetPipelinedResponsePoolCount<ProduceRequest, ProduceResponse>()
                    >= expectedAfterReturn,
                TimeSpan.FromSeconds(10),
                pollIntervalMs: 10,
                description: "acknowledged response ownership source to return to pool");
        }
    }

    [Test]
    public async Task Producer_ProduceWithAcksNone_SuccessfullyProduces()
    {
        // With acks=0, Kafka doesn't send a response, so this is fire-and-forget.
        // The producer returns immediately without waiting for broker acknowledgment.
        // Offset will be -1 since we don't receive it from the broker.

        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        // Acks.None cannot observe or retry a request rejected while the new partition leader
        // is still becoming ready. Prove readiness with an acknowledged write first.
        await using (IKafkaProducer<string, string> warmupProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-acks-none-warmup")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            await warmupProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "warmup",
                Value = "warmup"
            }, CancellationToken.None);
        }

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-acks-none")
            .WithAcks(Acks.None)
            .WithIdempotence(false)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1"
        }, CancellationToken.None);

        // Assert - topic and partition are known, but offset is -1 for fire-and-forget
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(metadata.Offset).IsEqualTo(-1); // Unknown for acks=0

        // Verify the message was actually produced by consuming it
        // Use Assign (not Subscribe) to skip consumer group join — avoids slow rebalance on CI
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-verify")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, metadata.Partition));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            if (msg.Key == "warmup")
            {
                continue;
            }

            await Assert.That(msg.Key).IsEqualTo("key1");
            await Assert.That(msg.Value).IsEqualTo("value1");
            break;
        }
    }

    [Test]
    public async Task Producer_ProduceWithNullKey_SuccessfullyProduces()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-null-key")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = null,
            Value = "value-without-key"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_ProduceWithHeaders_SuccessfullyProduces()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-headers")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var headers = new Headers
        {
            { "header1", "value1"u8.ToArray() },
            { "header2", "value2"u8.ToArray() }
        };

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1",
            Headers = headers
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_ProduceToSpecificPartition_SuccessfullyProduces()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-partition")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1",
            Partition = 1
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsEqualTo(1);
    }

    [Test]
    public async Task Producer_ProduceMultipleMessages_AllSucceed()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 10;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-batch")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        var tasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            tasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None));
        }

        var results = new List<RecordMetadata>();
        foreach (ValueTask<RecordMetadata> task in tasks)
        {
            results.Add(await task);
        }

        // Assert
        await Assert.That(results).Count().IsEqualTo(MessageCount);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task Producer_ProduceWithCustomTimestamp_SuccessfullyProduces()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        DateTimeOffset timestamp = DateTimeOffset.UtcNow.AddHours(-1);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-timestamp")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1",
            Timestamp = timestamp
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_ProduceLargeMessage_SuccessfullyProduces()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string largeValue = new string('x', 100_000); // 100KB message

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-large")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "large-key",
            Value = largeValue
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_ProduceEmptyValue_SuccessfullyProduces()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-empty")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = string.Empty
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_Flush_WaitsForPendingMessages()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-flush")
            .WithLinger(TimeSpan.FromMilliseconds(1000)) // Long linger to test flush
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - produce without awaiting
        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1"
        }, CancellationToken.None);

        // Flush should complete the pending produce
        await producer.FlushWithTimeoutAsync();
        RecordMetadata metadata = await produceTask;

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithDefaultPartitioner_SticksNullKeysBeforeBatchCompletes()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-default-sticky")
            .WithLinger(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - fire-and-forget callbacks avoid awaited-produce micro-linger, so the
        // configured linger keeps the current batch open while all partition choices happen.
        var results = new RecordMetadata?[10];
        int callbackCount = 0;
        var callbacksCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (int i = 0; i < 10; i++)
        {
            int index = i;
            await producer.FireAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = null,
                Value = $"value-{i}"
            }, (metadata, error) =>
            {
                if (error is not null)
                {
                    callbacksCompleted.TrySetException(error);
                    return;
                }

                results[index] = metadata;
                if (Interlocked.Increment(ref callbackCount) == results.Length)
                {
                    callbacksCompleted.TrySetResult();
                }
            });
        }

        await producer.FlushWithTimeoutAsync();
        await callbacksCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert - default partitioner sticks null-key messages before batch completion.
        await Assert.That(results.Any(static result => !result.HasValue)).IsFalse();
        var partitions = results.Select(static result => result.GetValueOrDefault().Partition).Distinct().ToList();
        await Assert.That(partitions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Producer_WithStickyPartitioner_SticksMessagesBeforeBatchCompletes()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-sticky")
            .WithPartitioner(PartitionerType.Sticky)
            .WithLinger(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - fire-and-forget callbacks avoid awaited-produce micro-linger, so the
        // configured linger keeps the current batch open while all partition choices happen.
        var results = new RecordMetadata?[10];
        int callbackCount = 0;
        var callbacksCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (int i = 0; i < 10; i++)
        {
            int index = i;
            await producer.FireAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = null,
                Value = $"value-{i}"
            }, (metadata, error) =>
            {
                if (error is not null)
                {
                    callbacksCompleted.TrySetException(error);
                    return;
                }

                results[index] = metadata;
                if (Interlocked.Increment(ref callbackCount) == results.Length)
                {
                    callbacksCompleted.TrySetResult();
                }
            });
        }

        await producer.FlushWithTimeoutAsync();
        await callbacksCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert - all messages choose the same sticky partition before batch completion.
        await Assert.That(results.Any(static result => !result.HasValue)).IsFalse();
        var partitions = results.Select(static result => result.GetValueOrDefault().Partition).Distinct().ToList();
        await Assert.That(partitions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Producer_WithStickyPartitioner_RotatesAcrossCompletedBatches()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-sticky-rotates")
            .WithPartitioner(PartitionerType.Sticky)
            .WithBatchSize(256)
            .WithLinger(TimeSpan.Zero)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - each awaited null-key message completes its batch before the next partition choice.
        var partitions = new HashSet<int>();
        for (int i = 0; i < 9; i++)
        {
            RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = null,
                Value = new string('x', 128)
            }, CancellationToken.None);
            partitions.Add(metadata.Partition);
        }

        // Assert - sticky partition advances as batches complete, so traffic spreads over time.
        await Assert.That(partitions.Count).IsGreaterThan(1);
    }

    [Test]
    public async Task Producer_WithRoundRobinPartitioner_DistributesMessages()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-roundrobin")
            .WithPartitioner(PartitionerType.RoundRobin)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - produce messages without keys
        var results = new List<RecordMetadata>();
        for (int i = 0; i < 9; i++)
        {
            RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = null,
                Value = $"value-{i}"
            }, CancellationToken.None);
            results.Add(metadata);
        }

        // Assert - should distribute across partitions
        var partitionCounts = results.GroupBy(r => r.Partition).ToDictionary(g => g.Key, g => g.Count());
        await Assert.That(partitionCounts.Count).IsEqualTo(3);
        // Each partition should have 3 messages
        foreach (int count in partitionCounts.Values)
        {
            await Assert.That(count).IsEqualTo(3);
        }
    }

    [Test]
    public async Task Producer_ConcurrentProducesToSameTopic_AllMessagesDelivered()
    {
        // Test high-contention scenario: multiple threads producing to the same topic
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int ThreadCount = 10;
        const int MessagesPerThread = 50;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-concurrent-same-topic")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var allResults = new System.Collections.Concurrent.ConcurrentBag<RecordMetadata>();
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        // Launch multiple threads producing concurrently
        Task[] tasks = Enumerable.Range(0, ThreadCount).Select(async threadId =>
        {
            for (int i = 0; i < MessagesPerThread; i++)
            {
                try
                {
                    RecordMetadata result = await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"thread-{threadId}-key-{i}",
                        Value = $"thread-{threadId}-value-{i}"
                    }, CancellationToken.None);
                    allResults.Add(result);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        // Assert
        await Assert.That(errors).Count().IsEqualTo(0).Because($"No errors should occur, but got: {string.Join("; ", errors.Take(5).Select(e => e.Message))}");
        await Assert.That(allResults).Count().IsEqualTo(ThreadCount * MessagesPerThread);

        // Verify all results reference the correct topic
        foreach (RecordMetadata result in allResults)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task Producer_ConcurrentProducersToDifferentTopics_ResponsesMatchRequests()
    {
        // Test isolation: multiple producers to different topics should never get mixed responses
        const int ProducerCount = 5;
        const int MessagesPerProducer = 20;

        string[] topics = new string[ProducerCount];
        var producers = new IKafkaProducer<string, string>[ProducerCount];

        // Create topics and producers
        for (int i = 0; i < ProducerCount; i++)
        {
            topics[i] = await KafkaContainer.CreateTestTopicAsync();
            producers[i] = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId($"test-producer-isolation-{i}")
                .WithAcks(Acks.All)
                .BuildAsync();
        }

        try
        {
            var allResults = new System.Collections.Concurrent.ConcurrentDictionary<int, List<RecordMetadata>>();
            var errors = new System.Collections.Concurrent.ConcurrentBag<(int ProducerId, string ExpectedTopic, string ActualTopic)>();

            // Launch all producers concurrently
            Task[] tasks = Enumerable.Range(0, ProducerCount).Select(async producerId =>
            {
                var results = new List<RecordMetadata>();
                string expectedTopic = topics[producerId];
                IKafkaProducer<string, string> producer = producers[producerId];

                for (int i = 0; i < MessagesPerProducer; i++)
                {
                    RecordMetadata result = await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = expectedTopic,
                        Key = $"producer-{producerId}-key-{i}",
                        Value = $"producer-{producerId}-value-{i}"
                    }, CancellationToken.None);

                    // Critical check: response topic must match what we sent
                    if (result.Topic != expectedTopic)
                    {
                        errors.Add((producerId, expectedTopic, result.Topic));
                    }

                    results.Add(result);
                }

                allResults[producerId] = results;
            }).ToArray();

            await Task.WhenAll(tasks);

            // Assert no response mismatches
            await Assert.That(errors).IsEmpty().Because(
                $"Response topic mismatches: {string.Join("; ", errors.Take(5).Select(e => $"Producer {e.ProducerId}: expected '{e.ExpectedTopic}', got '{e.ActualTopic}'"))}");

            // Verify all producers got all their messages
            for (int i = 0; i < ProducerCount; i++)
            {
                await Assert.That(allResults[i]).Count().IsEqualTo(MessagesPerProducer);
            }
        }
        finally
        {
            foreach (IKafkaProducer<string, string> producer in producers)
            {
                await producer.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task Producer_HighThroughput_HandlesLoadWithoutErrors()
    {
        // Stress test: high message volume from single producer
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 6);
        const int TotalMessages = 1000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-high-throughput")
            .WithIdempotence(false) // Disable idempotence for Acks.Leader throughput
            .WithAcks(Acks.Leader) // Faster acks for throughput test
            .WithLinger(TimeSpan.FromMilliseconds(5)) // Small linger for batching
            .WithBatchSize(65536) // Larger batches
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var pendingTasks = new List<ValueTask<RecordMetadata>>(TotalMessages);
        var errors = new List<Exception>();

        // Fire all messages as fast as possible
        for (int i = 0; i < TotalMessages; i++)
        {
            pendingTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i:D6}"
            }, CancellationToken.None));
        }

        // Await all results
        var results = new List<RecordMetadata>(TotalMessages);
        foreach (ValueTask<RecordMetadata> task in pendingTasks)
        {
            try
            {
                results.Add(await task);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        // Assert
        await Assert.That(errors).Count().IsEqualTo(0).Because($"Errors: {string.Join("; ", errors.Take(5).Select(e => e.Message))}");
        await Assert.That(results).Count().IsEqualTo(TotalMessages);

        // All results should have valid offsets and correct topic
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task Producer_BurstTraffic_RecoversBetweenBursts()
    {
        // Test burst traffic pattern: bursts followed by idle periods
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int BurstCount = 5;
        const int MessagesPerBurst = 100;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-burst")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var allResults = new List<RecordMetadata>();

        for (int burst = 0; burst < BurstCount; burst++)
        {
            var burstTasks = new List<ValueTask<RecordMetadata>>();

            // Send burst of messages
            for (int i = 0; i < MessagesPerBurst; i++)
            {
                burstTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"burst-{burst}-key-{i}",
                    Value = $"burst-{burst}-value-{i}"
                }, CancellationToken.None));
            }

            // Wait for all burst messages
            foreach (ValueTask<RecordMetadata> task in burstTasks)
            {
                RecordMetadata result = await task;
                await Assert.That(result.Topic).IsEqualTo(topic);
                allResults.Add(result);
            }

            // Short idle period between bursts
            await Task.Delay(50);
        }

        await Assert.That(allResults).Count().IsEqualTo(BurstCount * MessagesPerBurst);
    }

    [Test]
    public async Task Producer_ParallelProducersSharedBootstrap_NoResponseCrossContamination()
    {
        // Critical test: verify responses never get mixed between producers sharing same broker
        const int Iterations = 10;
        const int MessagesPerIteration = 10;

        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            string topicA = await KafkaContainer.CreateTestTopicAsync();
            string topicB = await KafkaContainer.CreateTestTopicAsync();

            await using IKafkaProducer<string, string> producerA = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId($"producer-a-{iteration}")
                .WithAcks(Acks.All)
                .BuildAsync();

            await using IKafkaProducer<string, string> producerB = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId($"producer-b-{iteration}")
                .WithAcks(Acks.All)
                .BuildAsync();

            var tasksA = new List<ValueTask<RecordMetadata>>();
            var tasksB = new List<ValueTask<RecordMetadata>>();

            // Interleave messages from both producers
            for (int i = 0; i < MessagesPerIteration; i++)
            {
                tasksA.Add(producerA.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topicA,
                    Key = $"a-key-{i}",
                    Value = $"a-value-{i}"
                }, CancellationToken.None));

                tasksB.Add(producerB.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topicB,
                    Key = $"b-key-{i}",
                    Value = $"b-value-{i}"
                }, CancellationToken.None));
            }

            // Verify producer A results all have topicA
            foreach (ValueTask<RecordMetadata> task in tasksA)
            {
                RecordMetadata result = await task;
                await Assert.That(result.Topic).IsEqualTo(topicA)
                    .Because($"Producer A should only receive responses for topicA, but got {result.Topic}");
            }

            // Verify producer B results all have topicB
            foreach (ValueTask<RecordMetadata> task in tasksB)
            {
                RecordMetadata result = await task;
                await Assert.That(result.Topic).IsEqualTo(topicB)
                    .Because($"Producer B should only receive responses for topicB, but got {result.Topic}");
            }
        }
    }

    [Test]
    public async Task Producer_MinimalCrossContaminationTest_SingleIteration()
    {
        // Minimal test: just two producers, one message each
        string topicA = await KafkaContainer.CreateTestTopicAsync();
        string topicB = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producerA = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("producer-a-minimal")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaProducer<string, string> producerB = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("producer-b-minimal")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Send one message from each producer concurrently
        ValueTask<RecordMetadata> taskA = producerA.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topicA,
            Key = "a-key",
            Value = "a-value"
        }, CancellationToken.None);

        ValueTask<RecordMetadata> taskB = producerB.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topicB,
            Key = "b-key",
            Value = "b-value"
        }, CancellationToken.None);

        RecordMetadata resultA = await taskA;
        RecordMetadata resultB = await taskB;

        await Assert.That(resultA.Topic).IsEqualTo(topicA)
            .Because($"Producer A should receive response for topicA, but got {resultA.Topic}");
        await Assert.That(resultB.Topic).IsEqualTo(topicB)
            .Because($"Producer B should receive response for topicB, but got {resultB.Topic}");
    }

    [Test]
    public async Task Producer_SequentialProducers_NoContamination()
    {
        // Test without any concurrency - should always pass
        string topicA = await KafkaContainer.CreateTestTopicAsync();
        string topicB = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producerA = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("producer-a-sequential")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Send from producer A first, wait for result
        RecordMetadata resultA = await producerA.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topicA,
            Key = "a-key",
            Value = "a-value"
        }, CancellationToken.None);

        await Assert.That(resultA.Topic).IsEqualTo(topicA);

        // Now create producer B and send
        await using IKafkaProducer<string, string> producerB = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("producer-b-sequential")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata resultB = await producerB.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topicB,
            Key = "b-key",
            Value = "b-value"
        }, CancellationToken.None);

        await Assert.That(resultB.Topic).IsEqualTo(topicB);
    }

    [Test]
    public async Task Producer_SynchronousProduce_SuccessfullyProducesMessage()
    {
        // Test fire-and-forget synchronous produce
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-sync")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - fire-and-forget send
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "sync-key",
            Value = "sync-value"
        }, CancellationToken.None);

        // Flush to ensure delivery
        await producer.FlushWithTimeoutAsync();

        // Verify by consuming
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-sync-verify")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That(msg.Key).IsEqualTo("sync-key");
            await Assert.That(msg.Value).IsEqualTo("sync-value");
            break;
        }
    }

    [Test]
    public async Task Producer_SynchronousProduceWithCallback_InvokesCallbackOnSuccess()
    {
        // Test synchronous produce with delivery callback
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var callbackInvoked = new TaskCompletionSource<(RecordMetadata Metadata, Exception? Error)>();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-callback")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - send with callback
        await producer.FireAsync(
            new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "callback-key",
                Value = "callback-value"
            },
            (metadata, error) => callbackInvoked.TrySetResult((metadata, error)));

        // Wait for callback
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        cts.Token.Register(() => callbackInvoked.TrySetCanceled());

        (RecordMetadata resultMetadata, Exception? resultError) = await callbackInvoked.Task;

        // Assert
        await Assert.That(resultError).IsNull();
        await Assert.That(resultMetadata.Topic).IsEqualTo(topic);
        await Assert.That(resultMetadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_FireAsyncWithFields_DeliversToPartitionWithTimestampAndHeaders()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3, keepOldRecords: true);
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(
            DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        var delivered = new TaskCompletionSource<(RecordMetadata Metadata, Exception? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-fire-fields")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.FireAsync(
            topic,
            "fields-key",
            "fields-value",
            Headers.Create("h", "v"),
            partition: 2,
            timestamp,
            (metadata, error) => delivered.TrySetResult((metadata, error)));
        await producer.FireAsync(
            topic, "no-handler-key", "no-handler-value", headers: null, partition: 2, timestamp, deliveryHandler: null);
        await producer.FlushWithTimeoutAsync();

        (RecordMetadata resultMetadata, Exception? resultError) = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(resultError).IsNull();
        await Assert.That(resultMetadata.Partition).IsEqualTo(2);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-fire-fields")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Subscribe(topic);

        var consumed = new List<(string? Key, int Partition, DateTimeOffset Timestamp, int HeaderCount)>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            consumed.Add((msg.Key, msg.Partition, msg.Timestamp, msg.Headers?.Count ?? 0));
            if (consumed.Count == 2)
            {
                break;
            }
        }

        await Assert.That(consumed[0]).IsEqualTo(("fields-key", 2, timestamp, 1));
        await Assert.That(consumed[1]).IsEqualTo(("no-handler-key", 2, timestamp, 0));
    }

    [Test]
    public async Task Producer_SynchronousProduceMultiple_FlushDeliverAll()
    {
        // Test multiple fire-and-forget produces followed by flush
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 100;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-sync-batch")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - fire-and-forget multiple messages
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Flush to ensure all delivered
        await producer.FlushWithTimeoutAsync();

        // Verify by consuming all messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-sync-batch-verify")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        int consumedCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            consumedCount++;
            if (consumedCount >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(consumedCount).IsEqualTo(MessageCount);
    }

    [Test]
    public async Task Producer_SynchronousProduceConcurrent_ThreadSafe()
    {
        // Test thread-safety of synchronous produce
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int ThreadCount = 10;
        const int MessagesPerThread = 50;
        int deliveredCount = 0;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-sync-concurrent")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - concurrent fire-and-forget sends with callbacks
        Task[] tasks = Enumerable.Range(0, ThreadCount).Select(threadId => Task.Run(async () =>
        {
            for (int i = 0; i < MessagesPerThread; i++)
            {
                await producer.FireAsync(
                    new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"thread-{threadId}-key-{i}",
                        Value = $"thread-{threadId}-value-{i}"
                    },
                    (metadata, error) =>
                    {
                        if (error is null)
                        {
                            Interlocked.Increment(ref deliveredCount);
                        }
                    });
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        await producer.FlushWithTimeoutAsync();

        // Allow callbacks to complete
        await Task.Delay(500);

        // Assert
        await Assert.That(deliveredCount).IsEqualTo(ThreadCount * MessagesPerThread);
    }

    [Test]
    public async Task MaxRecordsPerBatch_SendsFullBatchesWithoutWaitingForLinger(CancellationToken cancellationToken)
    {
        // A minute of linger: only the record-count limit can send a batch before FlushAsync.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLinger(TimeSpan.FromMinutes(1))
            .WithMaxRecordsPerBatch(3)
            .BuildAsync(cancellationToken);

        var delivered = new System.Collections.Concurrent.ConcurrentQueue<RecordMetadata>();
        var firstSixDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnDelivery(RecordMetadata metadata, Exception? error)
        {
            if (error is not null)
            {
                firstSixDelivered.TrySetException(error);
                return;
            }

            delivered.Enqueue(metadata);
            if (delivered.Count == 6)
            {
                firstSixDelivered.TrySetResult();
            }
        }

        for (int i = 0; i < 7; i++)
        {
            await producer.FireAsync(
                new ProducerMessage<string, string> { Topic = topic, Partition = 0, Key = $"key-{i}", Value = $"value-{i}" },
                OnDelivery);
        }

        await firstSixDelivered.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        // The seventh record is alone in an open batch that waits for linger.
        await Assert.That(delivered.Count).IsEqualTo(6);

        await producer.FlushAsync(cancellationToken);

        await Assert.That(delivered.Count).IsEqualTo(7);
        await Assert.That(delivered.Select(metadata => metadata.Offset).Order().ToArray())
            .IsEquivalentTo(Enumerable.Range(0, 7).Select(offset => (long)offset).ToArray(), EqualityComparer<long>.Default);
    }
}
