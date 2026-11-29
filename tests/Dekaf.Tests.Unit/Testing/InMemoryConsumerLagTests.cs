using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryConsumerLagTests
{
    private static readonly TopicPartition s_partition = new("events", 0);

    [Test]
    public async Task CurrentLag_TracksClusterEndAndAssignment()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_partition.Topic);
        var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = s_partition.Topic,
                Partition = s_partition.Partition,
                Key = $"key-{i}",
                Value = $"value-{i}"
            });
        }

        await using var consumer = new InMemoryConsumer<string, string>(cluster);
        await Assert.That(consumer.GetCurrentLag(s_partition)).IsNull();

        consumer.IncrementalAssign([
            new TopicPartitionOffset(s_partition.Topic, s_partition.Partition, 1)
        ]);

        await Assert.That(consumer.GetCurrentLag(s_partition)).IsEqualTo(2);
        await Assert.That(await consumer.QueryCurrentLagAsync(s_partition)).IsEqualTo(2);

        consumer.IncrementalUnassign([s_partition]);
        await Assert.That(consumer.GetCurrentLag(s_partition)).IsNull();
    }

    [Test]
    public async Task CurrentLag_AfterGroupRebalance_ReturnsNullForPartitionNoLongerOwned()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_partition.Topic, partitionCount: 2);
        var options = new InMemoryConsumerOptions
        {
            GroupId = "lag-group",
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        await using var first = new InMemoryConsumer<string, string>(cluster, options);
        first.Subscribe(s_partition.Topic);
        IReadOnlySet<TopicPartition> initiallyOwned = first.Assignment;
        await using var second = new InMemoryConsumer<string, string>(cluster, options);
        second.Subscribe(s_partition.Topic);
        IReadOnlySet<TopicPartition> currentlyOwned = first.Assignment;
        TopicPartition lostPartition = initiallyOwned.Except(currentlyOwned).Single();

        await Assert.That(first.GetCurrentLag(lostPartition)).IsNull();
        await Assert.That(await first.QueryCurrentLagAsync(lostPartition)).IsNull();
    }

    [Test]
    public async Task CurrentLag_GroupRebalanceDuringWatermarkRead_ReturnsNull()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_partition.Topic, partitionCount: 2);
        var firstOptions = new InMemoryConsumerOptions
        {
            GroupId = "lag-race-group",
            MemberId = "first",
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        var secondOptions = new InMemoryConsumerOptions
        {
            GroupId = firstOptions.GroupId,
            MemberId = "second",
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        await using var first = new InMemoryConsumer<string, string>(cluster, firstOptions);
        await using var second = new InMemoryConsumer<string, string>(cluster, secondOptions);
        first.Subscribe(s_partition.Topic);
        var transferredPartition = new TopicPartition(s_partition.Topic, 1);
        first.Seek(new TopicPartitionOffset(
            transferredPartition.Topic,
            transferredPartition.Partition,
            0));
        InMemoryConsumer<string, string>.AfterLagWatermarkReadForTest = () =>
        {
            InMemoryConsumer<string, string>.AfterLagWatermarkReadForTest = null;
            second.Subscribe(s_partition.Topic);
        };

        try
        {
            await Assert.That(first.GetCurrentLag(transferredPartition)).IsNull();
            await Assert.That(first.Assignment).DoesNotContain(transferredPartition);
        }
        finally
        {
            InMemoryConsumer<string, string>.AfterLagWatermarkReadForTest = null;
        }
    }

    [Test]
    public async Task QueryCurrentLagAsync_HonorsCancellation()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_partition.Topic);
        await using var consumer = new InMemoryConsumer<string, string>(cluster);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.That(() =>
            {
                _ = consumer.QueryCurrentLagAsync(s_partition, cancellation.Token);
            })
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task CurrentLag_ReadCommittedStopsAtOngoingTransactionBoundary()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_partition.Topic);
        await using var transactionalProducer = new InMemoryProducer<string, string>(cluster);
        await transactionalProducer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = transactionalProducer.BeginTransaction();
        _ = await transaction.ProduceAsync(s_partition.Topic, "key", "pending");
        await using var ordinaryProducer = new InMemoryProducer<string, string>(cluster);
        _ = await ordinaryProducer.ProduceAsync(s_partition.Topic, "key", "following");
        await using var readCommitted = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { IsolationLevel = IsolationLevel.ReadCommitted });
        await using var readUncommitted = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { IsolationLevel = IsolationLevel.ReadUncommitted });
        readCommitted.IncrementalAssign([
            new TopicPartitionOffset(s_partition.Topic, s_partition.Partition, 0)
        ]);
        readUncommitted.IncrementalAssign([
            new TopicPartitionOffset(s_partition.Topic, s_partition.Partition, 0)
        ]);

        await Assert.That(readCommitted.GetCurrentLag(s_partition)).IsEqualTo(0);
        await Assert.That(await readCommitted.QueryCurrentLagAsync(s_partition)).IsEqualTo(0);
        await Assert.That(readUncommitted.GetCurrentLag(s_partition)).IsEqualTo(2);

        await transaction.CommitAsync();

        await Assert.That(readCommitted.GetCurrentLag(s_partition)).IsEqualTo(3);
    }

    [Test]
    public async Task CurrentLag_ReadCommittedAdvancesPastAbortedTransactionTail()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(s_partition.Topic);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            _ = await transaction.ProduceAsync(s_partition.Topic, "key", "aborted");
            await transaction.AbortAsync();
        }

        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { IsolationLevel = IsolationLevel.ReadCommitted });
        consumer.IncrementalAssign([
            new TopicPartitionOffset(s_partition.Topic, s_partition.Partition, 0)
        ]);

        await Assert.That(consumer.GetCurrentLag(s_partition)).IsEqualTo(2);

        using var cancellation = new CancellationTokenSource();
        Task<ConsumeResult<string, string>?> pendingConsume = consumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan, cancellation.Token).AsTask();
        await Assert.That(consumer.GetCurrentLag(s_partition)).IsEqualTo(0);
        cancellation.Cancel();
        await Assert.That(async () => await pendingConsume).Throws<OperationCanceledException>();
    }
}
