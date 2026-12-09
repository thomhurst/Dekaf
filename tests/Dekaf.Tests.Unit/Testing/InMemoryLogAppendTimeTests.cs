using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryLogAppendTimeTests
{
    private const string TimestampTypeConfig = "message.timestamp.type";
    private static readonly TopicPartition s_partition = new("events", 0);
    private static readonly DateTimeOffset s_producerTime = DateTimeOffset.UnixEpoch.AddDays(20000);

    [Test]
    [Arguments(false, "LogAppendTime")]
    [Arguments(true, "LogAppendTime")]
    // Kafka trims the value, as it does for every string configuration.
    [Arguments(false, " LogAppendTime ")]
    public async Task Produce_StoresAndReportsAppendTime(bool delayed, string timestampType)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(timestampType);
        if (delayed)
        {
            // A delay takes the asynchronous append path.
            cluster.ProduceLatency = TimeSpan.FromMilliseconds(1);
        }

        DateTimeOffset before = CurrentMillisecond();
        RecordMetadata metadata = await ProduceAsync(cluster);
        DateTimeOffset after = DateTimeOffset.UtcNow;

        await Assert.That(metadata.Timestamp).IsBetween(before, after);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5));
        await Assert.That(consumed!.Value.Timestamp).IsEqualTo(metadata.Timestamp);
        await Assert.That(consumed.Value.TimestampType).IsEqualTo(TimestampType.LogAppendTime);
    }

    [Test]
    [Arguments(null)]
    [Arguments("CreateTime")]
    public async Task Produce_WithoutLogAppendTime_KeepsProducerTimestamp(string? timestampType)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(timestampType);

        RecordMetadata metadata = await ProduceAsync(cluster);

        await Assert.That(metadata.Timestamp).IsEqualTo(s_producerTime);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5));
        await Assert.That(consumed!.Value.Timestamp).IsEqualTo(s_producerTime);
        await Assert.That(consumed.Value.TimestampType).IsEqualTo(TimestampType.CreateTime);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Batch_AfterSettingChanges_KeepsTimestampAndTypeOfEachRecord(bool raw)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(timestampType: null);
        var expected = new List<(long Offset, long TimestampMs, TimestampType Type)>();
        await ProduceExpectedAsync(TimestampType.CreateTime);
        await SetTimestampTypeAsync(cluster, ConfigAlter.Set(TimestampTypeConfig, "LogAppendTime"));
        await ProduceExpectedAsync(TimestampType.LogAppendTime);
        await WaitForNextMillisecondAsync();
        await ProduceExpectedAsync(TimestampType.LogAppendTime);
        await SetTimestampTypeAsync(cluster, ConfigAlter.Delete(TimestampTypeConfig));
        await ProduceExpectedAsync(TimestampType.CreateTime);

        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        var actual = new List<(long Offset, long TimestampMs, TimestampType Type)>();
        if (raw)
        {
            await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync().GetAsyncEnumerator();
            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            foreach (ConsumeRawRecord record in batches.Current)
            {
                actual.Add((record.Offset, record.TimestampMs, record.TimestampType));
            }
        }
        else
        {
            await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();
            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            foreach (ConsumeResult<string, string> record in batches.Current)
            {
                actual.Add((record.Offset, record.Timestamp.ToUnixTimeMilliseconds(), record.TimestampType));
            }
        }

        await Assert.That(actual.SequenceEqual(expected)).IsTrue();

        async Task ProduceExpectedAsync(TimestampType type)
        {
            for (int i = 0; i < 2; i++)
            {
                RecordMetadata metadata = await ProduceAsync(cluster, s_producerTime.AddMinutes(expected.Count));
                expected.Add((metadata.Offset, metadata.Timestamp.ToUnixTimeMilliseconds(), type));
            }
        }
    }

    [Test]
    public async Task OffsetLookups_UseAppendTime()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync("LogAppendTime");
        // With the producer's timestamp, this record would match every lookup below.
        RecordMetadata first = await ProduceAsync(cluster, DateTimeOffset.UtcNow.AddDays(1));
        await WaitForNextMillisecondAsync();
        RecordMetadata second = await ProduceAsync(cluster);
        long appendTime = second.Timestamp.ToUnixTimeMilliseconds();

        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster);
        IReadOnlyDictionary<TopicPartition, long> offsets = await consumer.GetOffsetsForTimesAsync(
            [new TopicPartitionTimestamp(s_partition, first.Timestamp.ToUnixTimeMilliseconds() + 1)]);
        await Assert.That(offsets[s_partition]).IsEqualTo(second.Offset);

        await using var admin = new InMemoryAdminClient(cluster);
        foreach (OffsetSpec spec in new[] { OffsetSpec.Timestamp, OffsetSpec.MaxTimestamp })
        {
            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> listed = await admin.ListOffsetsAsync(
                [new TopicPartitionOffsetSpec { TopicPartition = s_partition, Spec = spec, Timestamp = appendTime }]);
            await Assert.That(listed[s_partition].Offset).IsEqualTo(second.Offset);
            await Assert.That(listed[s_partition].Timestamp).IsEqualTo(appendTime);
        }
    }

    [Test]
    public async Task ShareConsumer_ReportsAppendTime()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync("LogAppendTime");
        RecordMetadata metadata = await ProduceAsync(cluster);
        await using var consumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { GroupId = "share", AutoOffsetReset = AutoOffsetReset.Earliest });
        consumer.Subscribe(s_partition.Topic);

        ShareConsumeResult<string, string> consumed = await consumer.PollAsync().FirstAsync();

        await Assert.That(consumed.TimestampMs).IsGreaterThan(s_producerTime.ToUnixTimeMilliseconds());
        await Assert.That(consumed.TimestampMs).IsEqualTo(metadata.Timestamp.ToUnixTimeMilliseconds());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeserializationFailure_ReportsAppendTime(bool share)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync("LogAppendTime");
        RecordMetadata metadata = await ProduceAsync(cluster);

        RecordDeserializationException? failure;
        if (share)
        {
            await using var consumer = new InMemoryShareConsumer<string, int>(
                cluster,
                Serializers.String,
                Serializers.Int32,
                new InMemoryShareConsumerOptions { GroupId = "share", AutoOffsetReset = AutoOffsetReset.Earliest });
            consumer.Subscribe(s_partition.Topic);
            failure = await Assert.That(async () => await consumer.PollAsync().FirstAsync())
                .Throws<RecordDeserializationException>();
        }
        else
        {
            await using var consumer = new InMemoryConsumer<string, int>(
                cluster,
                Serializers.String,
                Serializers.Int32,
                new InMemoryConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest });
            consumer.Assign(s_partition);
            failure = await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5)))
                .Throws<RecordDeserializationException>();
        }

        await Assert.That(failure!.TimestampType).IsEqualTo(TimestampType.LogAppendTime);
        await Assert.That(failure.Timestamp).IsEqualTo(metadata.Timestamp);
    }

    [Test]
    public async Task AsyncDeserializer_ReportsAppendTime()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync("LogAppendTime");
        RecordMetadata metadata = await ProduceAsync(cluster);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            Serializers.String,
            new AsyncStringDeserializer(),
            new InMemoryConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest });
        consumer.Assign(s_partition);

        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5));

        await Assert.That(consumed!.Value.Timestamp).IsEqualTo(metadata.Timestamp);
        await Assert.That(consumed.Value.TimestampType).IsEqualTo(TimestampType.LogAppendTime);
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync(string? timestampType)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.CreateTopicsAsync(
        [
            new NewTopic
            {
                Name = s_partition.Topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = timestampType is null
                    ? null
                    : new Dictionary<string, string> { [TimestampTypeConfig] = timestampType }
            }
        ]);
        return cluster;
    }

    private static async Task SetTimestampTypeAsync(InMemoryKafkaCluster cluster, ConfigAlter change)
    {
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [ConfigResource.Topic(s_partition.Topic)] = [change]
        });
    }

    private static async Task<RecordMetadata> ProduceAsync(InMemoryKafkaCluster cluster, DateTimeOffset? timestamp = null)
    {
        await using var producer = new InMemoryProducer<string, string>(cluster);
        return await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = s_partition.Topic,
            Key = "k",
            Value = "v",
            Timestamp = timestamp ?? s_producerTime
        });
    }

    private static InMemoryConsumer<string, string> CreateConsumer(InMemoryKafkaCluster cluster)
    {
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest });
        consumer.Assign(s_partition);
        return consumer;
    }

    private static DateTimeOffset CurrentMillisecond()
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static async Task WaitForNextMillisecondAsync()
    {
        DateTimeOffset start = CurrentMillisecond();
        while (CurrentMillisecond() <= start)
        {
            await Task.Delay(1);
        }
    }

    private sealed class AsyncStringDeserializer : IAsyncDeserializer<string>
    {
        public async ValueTask<string> DeserializeAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return Serializers.String.Deserialize(data, context);
        }
    }
}
