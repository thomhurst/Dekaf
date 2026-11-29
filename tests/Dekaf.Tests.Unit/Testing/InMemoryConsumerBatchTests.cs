using System.Text;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryConsumerBatchTests
{
    private static readonly TopicPartition s_partition0 = new("topic", 0);
    private static readonly TopicPartition s_partition1 = new("topic", 1);

    [Test]
    public async Task ConsumeBatchAsync_YieldsOnePartitionPerBatch()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 2);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0, s_partition1);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(s_partition0);
        await Assert.That(Values(batches.Current)).IsEquivalentTo(["p0-0", "p0-1", "p0-2"]);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(s_partition1);
        await Assert.That(Values(batches.Current)).IsEquivalentTo(["p1-0", "p1-1"]);
        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SkippedBatch_DoesNotBlockOtherPartitions(bool raw)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 2, partition1: 2);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0, s_partition1);

        var partitions = new List<TopicPartition>();
        if (raw)
        {
            await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync().GetAsyncEnumerator();
            for (int i = 0; i < 3 && await batches.MoveNextAsync(); i++)
            {
                partitions.Add(batches.Current.TopicPartition);
            }
        }
        else
        {
            await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();
            for (int i = 0; i < 3 && await batches.MoveNextAsync(); i++)
            {
                partitions.Add(batches.Current.TopicPartition);
            }
        }

        // Skipped batches are redelivered, but only after the other partition's batch.
        await Assert.That(partitions).IsEquivalentTo([s_partition0, s_partition1, s_partition0]);
    }

    [Test]
    public async Task ConsumeBatchAsync_UnenumeratedBatch_IsRedelivered()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 2, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();

        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([0L, 1L]);
    }

    [Test]
    public async Task ConsumeBatchAsync_PartialEnumeration_ProvesOnlyEnumeratedRecords()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        foreach (ConsumeResult<string, string> record in batches.Current)
        {
            if (record.Offset == 1)
            {
                break;
            }
        }

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([2L]);
    }

    [Test]
    public async Task ConsumeBatchAsync_AutoCommit_CommitsProvenBatch()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 1);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Auto);
        consumer.Subscribe("topic");
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        _ = Offsets(batches.Current);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsNull();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(3);
    }

    [Test]
    public async Task ConsumeBatchAsync_ExplicitCommitDuringBatch_CommitsEnumeratedRecords()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        foreach (ConsumeResult<string, string> record in batches.Current)
        {
            if (record.Offset == 1)
            {
                break;
            }
        }

        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(2);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([2L]);
    }

    [Test]
    public async Task ConsumeBatchAsync_ExplicitCommitAfterBreakingStream_CommitsEnumeratedRecords()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync())
        {
            _ = Offsets(batch);
            break;
        }

        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(3);
        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(3);
    }

    [Test]
    public async Task ConsumeBatchAsync_ExplicitCommitThenBreakingStream_DoesNotRedeliverCommittedRecords()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync())
        {
            foreach (ConsumeResult<string, string> record in batch)
            {
                if (record.Offset == 1)
                {
                    break;
                }
            }

            await consumer.CommitAsync();
            break;
        }

        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(2);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([2L]);
    }

    [Test]
    public async Task ConsumeBatchAsync_RecordsEnumeratedAfterExplicitCommit_StayUnprovenAfterBreak()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync())
        {
            using ConsumeBatch<string, string>.Enumerator records = batch.GetEnumerator();
            _ = records.MoveNext();
            await consumer.CommitAsync();
            _ = records.MoveNext();
            break;
        }

        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(1);
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(2);
        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumeBatchAsync_OnDeliveryCommitThenBreak_KeepsLaterStoredOffset()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using (var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
        {
            GroupId = "group",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = OffsetCommitMode.Auto,
            OffsetStoreTiming = OffsetStoreTiming.OnDelivery
        }))
        {
            consumer.Assign(s_partition0);
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync())
            {
                using ConsumeBatch<string, string>.Enumerator records = batch.GetEnumerator();
                _ = records.MoveNext();
                await consumer.CommitAsync();
                _ = records.MoveNext();
                break;
            }

            await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
            await consumer.CloseAsync();
        }

        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumeBatchAsync_BreakingStreamWithoutCommit_RedeliversBatch()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 2, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync())
        {
            _ = Offsets(batch);
            break;
        }

        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([0L, 1L]);
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumeRawBatchAsync_ExplicitCommitAfterBreakingStream_CommitsEnumeratedRecords()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 2, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync())
        {
            foreach (ConsumeRawRecord _ in batch)
            {
            }

            break;
        }

        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumeBatchAsync_PausedDuringIteration_HoldsRemainingRecords()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 1);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0, s_partition1);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        var delivered = new List<long>();
        foreach (ConsumeResult<string, string> record in batches.Current)
        {
            delivered.Add(record.Offset);
            consumer.Pause(s_partition0);
        }

        await Assert.That(delivered).IsEquivalentTo([0L]);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(s_partition1);
        _ = Offsets(batches.Current);

        consumer.Resume(s_partition0);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([1L, 2L]);
    }

    [Test]
    public async Task ConsumeBatchAsync_SeekDuringIteration_StopsBatchAndResumesAtSeekOffset()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        var delivered = new List<long>();
        foreach (ConsumeResult<string, string> record in batches.Current)
        {
            delivered.Add(record.Offset);
            consumer.Seek(new TopicPartitionOffset("topic", 0, 2));
        }

        await Assert.That(delivered).IsEquivalentTo([0L]);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([2L]);
    }

    [Test]
    public async Task ConsumeBatchAsync_SeekToBatchStartDuringIteration_StopsBatchAndReplays()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Auto);
        consumer.Assign(s_partition0);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        var delivered = new List<long>();
        foreach (ConsumeResult<string, string> record in batches.Current)
        {
            delivered.Add(record.Offset);
            consumer.Seek(new TopicPartitionOffset("topic", 0, 0));
        }

        await Assert.That(delivered).IsEquivalentTo([0L]);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([0L, 1L, 2L]);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsNull();
    }

    [Test]
    public async Task ConsumeBatchAsync_ReassignedAtBatchStartDuringIteration_StopsBatchAndReplays()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync(partition0: 3, partition1: 0);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        var delivered = new List<long>();
        foreach (ConsumeResult<string, string> record in batches.Current)
        {
            delivered.Add(record.Offset);
            consumer.IncrementalUnassign([s_partition0]);
            consumer.IncrementalAssign([new TopicPartitionOffset("topic", 0, 0)]);
        }

        await Assert.That(delivered).IsEquivalentTo([0L]);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Offsets(batches.Current)).IsEquivalentTo([0L, 1L, 2L]);
    }

    [Test]
    public async Task ConsumeBatchAsync_ReadCommitted_SkipsAbortedRecords()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic", 1);
        await using (var producer = new InMemoryProducer<string, string>(cluster))
        {
            await ProduceAsync(producer, 0, "before");
        }

        await using (var transactional = new InMemoryProducer<string, string>(
                         cluster,
                         new InMemoryProducerOptions { TransactionalId = "tx" }))
        {
            await transactional.InitTransactionsAsync();
            await using ITransaction<string, string> transaction = transactional.BeginTransaction();
            await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "topic",
                Partition = 0,
                Key = "key",
                Value = "aborted"
            });
            await transaction.AbortAsync();
        }

        await using (var producer = new InMemoryProducer<string, string>(cluster))
        {
            await ProduceAsync(producer, 0, "after");
        }

        await using var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = OffsetCommitMode.Manual,
            IsolationLevel = IsolationLevel.ReadCommitted
        });
        consumer.Assign(s_partition0);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(Values(batches.Current)).IsEquivalentTo(["before", "after"]);
    }

    [Test]
    public async Task ConsumeRawBatchAsync_YieldsRawRecordsAndRedeliversUnenumeratedBatch()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic", 1);
        await using (var producer = new InMemoryProducer<string, string>(cluster))
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "topic",
                Partition = 0,
                Key = "key",
                Value = "value",
                Headers = new Headers { { "trace", "abc"u8.ToArray() } }
            });
        }

        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, OffsetCommitMode.Manual);
        consumer.Assign(s_partition0);
        await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        var records = new List<(long Offset, string Key, string Value, string Header)>();
        foreach (ConsumeRawRecord record in batches.Current)
        {
            Header header = record.Headers.Span[0];
            records.Add((
                record.Offset,
                Encoding.UTF8.GetString(record.Key.Span),
                Encoding.UTF8.GetString(record.Value.Span),
                header.Key + "=" + Encoding.UTF8.GetString(header.Value.Span)));
        }

        await Assert.That(records).IsEquivalentTo([(0L, "key", "value", "trace=abc")]);
        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(0);
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync(int partition0, int partition1)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic", 2);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < partition0; i++)
        {
            await ProduceAsync(producer, 0, $"p0-{i}");
        }

        for (int i = 0; i < partition1; i++)
        {
            await ProduceAsync(producer, 1, $"p1-{i}");
        }

        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster, OffsetCommitMode mode)
    {
        return new(cluster, new InMemoryConsumerOptions
        {
            GroupId = "group",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = mode
        });
    }

    private static ValueTask<RecordMetadata> ProduceAsync(
        InMemoryProducer<string, string> producer, int partition, string value)
    {
        return producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "topic",
            Partition = partition,
            Key = "key",
            Value = value
        });
    }

    private static List<string> Values(ConsumeBatch<string, string> batch)
    {
        return Project(batch, static record => record.Value);
    }

    private static List<long> Offsets(ConsumeBatch<string, string> batch)
    {
        return Project(batch, static record => record.Offset);
    }

    private static List<T> Project<T>(
        ConsumeBatch<string, string> batch, Func<ConsumeResult<string, string>, T> select)
    {
        var projected = new List<T>();
        foreach (ConsumeResult<string, string> record in batch)
        {
            projected.Add(select(record));
        }

        return projected;
    }
}
