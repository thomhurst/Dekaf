using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

[Category("Consumer")]
[NotInParallel("RackAwareKafkaContainer")]
[ClassDataSource<RackAwareKafkaContainer>(Shared = SharedType.PerTestSession)]
public sealed class ConsumerRackAwarenessIntegrationTests(RackAwareKafkaContainer kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RackAwarePrefetch_PreservesEveryPartitionSequence(bool batch)
    {
        const int Partitions = 6;
        const int RecordsPerPartition = 10_000;
        string topic = await kafka.CreateTopicWithRemoteLeaderAndLocalFollowerAsync(Partitions);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using (IKafkaProducer<string, byte[]> producer = await Kafka.CreateProducer<string, byte[]>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithAcks(Acks.All)
            .WithIdempotence(true)
            .WithBatchSize(1024 * 1024)
            .BuildAsync(timeout.Token))
        {
            byte[] value = new byte[1000];
            for (int offset = 0; offset < RecordsPerPartition; offset++)
            {
                for (int partition = 0; partition < Partitions; partition++)
                {
                    await producer.FireAsync(new ProducerMessage<string, byte[]>
                    {
                        Topic = topic,
                        Partition = partition,
                        Key = "key",
                        Value = value
                    });
                }
            }

            await producer.FlushAsync(timeout.Token);
        }

        // Real connections exercise routing changes; no response or connection wrapper.
        await using var consumer = new KafkaConsumer<string, byte[]>(new ConsumerOptions
        {
            BootstrapServers = kafka.BootstrapServers.Split(','),
            ClientRack = "rack-a",
            AutoOffsetReset = AutoOffsetReset.None,
            OffsetCommitMode = OffsetCommitMode.Manual,
            EnableAutoOffsetStore = false,
            EnableFetchSessions = false,
            ConnectionsPerBroker = 3,
            MaxConnectionsPerBroker = 3,
            EnableAdaptiveConnections = false,
            PrefetchPipelineDepth = 5,
            MaxPartitionFetchBytes = 1024 * 1024,
            FetchMaxBytes = 16 * 1024 * 1024
        }, Serializers.String, Serializers.ByteArray);
        await consumer.InitializeAsync(timeout.Token);
        consumer.IncrementalAssign(Enumerable.Range(0, Partitions)
            .Select(partition => new TopicPartitionOffset(topic, partition, 0)).ToArray());
        long[] nextOffsets = new long[Partitions];
        int consumed = 0;

        void Verify(ConsumeResult<string, byte[]> record)
        {
            long expected = nextOffsets[record.Partition];
            if (record.Offset != expected || expected >= RecordsPerPartition)
            {
                throw new InvalidOperationException($"Partition {record.Partition}: got {record.Offset}, expected {expected}.");
            }

            nextOffsets[record.Partition]++;
            consumed++;
        }

        if (batch)
        {
            await foreach (ConsumeBatch<string, byte[]> records in consumer.ConsumeBatchAsync(timeout.Token))
            {
                foreach (ConsumeResult<string, byte[]> record in records)
                {
                    Verify(record);
                }

                if (consumed == Partitions * RecordsPerPartition)
                {
                    break;
                }
            }
        }
        else
        {
            await foreach (ConsumeResult<string, byte[]> record in consumer.ConsumeAsync(timeout.Token))
            {
                Verify(record);
                if (consumed == Partitions * RecordsPerPartition)
                {
                    break;
                }
            }
        }

        await Assert.That(nextOffsets.All(static offset => offset == RecordsPerPartition)).IsTrue();
    }

    [Test]
    public async Task Consumer_WithClientRack_FetchesFromPreferredReadReplica()
    {
        string topic = await kafka.CreateTopicWithRemoteLeaderAndLocalFollowerAsync().ConfigureAwait(false);

        await ProduceAsync(kafka.BootstrapServers, topic, key: "first", value: "first").ConfigureAwait(false);

        using var logs = new CapturingLoggerProvider();
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(logs);
        });

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId($"rack-aware-consumer-{Guid.NewGuid():N}")
            .WithClientRack("rack-a")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(loggerFactory)
            .BuildAsync()
            .ConfigureAwait(false);

        consumer.Assign(new TopicPartition(topic, 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);
        await Assert.That(first).IsNotNull();
        await Assert.That(first!.Value.Value).IsEqualTo("first");

        await ProduceAsync(kafka.BootstrapServers, topic, key: "second", value: "second").ConfigureAwait(false);

        ConsumeResult<string, string>? second = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Value.Value).IsEqualTo("second");

        await WaitForPreferredReadReplicaLogAsync(logs, topic).ConfigureAwait(false);
    }

    private static async Task ProduceAsync(string bootstrapServers, string topic, string key, string value)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithClientId($"rack-aware-producer-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync()
            .ConfigureAwait(false);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = 0,
            Key = key,
            Value = value
        }, CancellationToken.None).ConfigureAwait(false);

        await producer.FlushWithTimeoutAsync().ConfigureAwait(false);
    }

    private static async Task WaitForPreferredReadReplicaLogAsync(
        CapturingLoggerProvider logs,
        string topic)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (logs.Entries.Any(entry =>
                entry.Message.Contains($"Fetching {topic}-0 from preferred read replica 2 instead of leader 1",
                    StringComparison.Ordinal)))
            {
                return;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Consumer did not fetch from preferred read replica 2.");
    }
}
