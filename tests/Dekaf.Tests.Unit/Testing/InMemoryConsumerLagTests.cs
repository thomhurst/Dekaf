using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryConsumerLagTests
{
    private static readonly TopicPartition Partition = new("events", 0);

    [Test]
    public async Task CurrentLag_TracksClusterEndAndAssignment()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Partition.Topic);
        var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = Partition.Topic,
                Partition = Partition.Partition,
                Key = $"key-{i}",
                Value = $"value-{i}"
            });
        }

        await using var consumer = new InMemoryConsumer<string, string>(cluster);
        await Assert.That(consumer.GetCurrentLag(Partition)).IsNull();

        consumer.IncrementalAssign([
            new TopicPartitionOffset(Partition.Topic, Partition.Partition, 1)
        ]);

        await Assert.That(consumer.GetCurrentLag(Partition)).IsEqualTo(2);
        await Assert.That(await consumer.QueryCurrentLagAsync(Partition)).IsEqualTo(2);

        consumer.IncrementalUnassign([Partition]);
        await Assert.That(consumer.GetCurrentLag(Partition)).IsNull();
    }

    [Test]
    public async Task CurrentLag_AfterGroupRebalance_ReturnsNullForPartitionNoLongerOwned()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Partition.Topic, partitionCount: 2);
        var options = new InMemoryConsumerOptions
        {
            GroupId = "lag-group",
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        await using var first = new InMemoryConsumer<string, string>(cluster, options);
        first.Subscribe(Partition.Topic);
        IReadOnlySet<TopicPartition> initiallyOwned = first.Assignment;
        await using var second = new InMemoryConsumer<string, string>(cluster, options);
        second.Subscribe(Partition.Topic);
        IReadOnlySet<TopicPartition> currentlyOwned = first.Assignment;
        TopicPartition lostPartition = initiallyOwned.Except(currentlyOwned).Single();

        await Assert.That(first.GetCurrentLag(lostPartition)).IsNull();
        await Assert.That(await first.QueryCurrentLagAsync(lostPartition)).IsNull();
    }

    [Test]
    public async Task CurrentLag_GroupRebalanceDuringWatermarkRead_ReturnsNull()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Partition.Topic, partitionCount: 2);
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
        first.Subscribe(Partition.Topic);
        var transferredPartition = new TopicPartition(Partition.Topic, 1);
        first.Seek(new TopicPartitionOffset(
            transferredPartition.Topic,
            transferredPartition.Partition,
            0));
        InMemoryConsumer<string, string>.AfterLagWatermarkReadForTest = () =>
        {
            InMemoryConsumer<string, string>.AfterLagWatermarkReadForTest = null;
            second.Subscribe(Partition.Topic);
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
        cluster.CreateTopic(Partition.Topic);
        await using var consumer = new InMemoryConsumer<string, string>(cluster);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.That(() =>
            {
                _ = consumer.QueryCurrentLagAsync(Partition, cancellation.Token);
            })
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task CurrentLag_ReadCommittedStopsAtOngoingTransactionBoundary()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Partition.Topic);
        await using var transactionalProducer = new InMemoryProducer<string, string>(cluster);
        await transactionalProducer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = transactionalProducer.BeginTransaction();
        _ = await transaction.ProduceAsync(Partition.Topic, "key", "pending");
        await using var ordinaryProducer = new InMemoryProducer<string, string>(cluster);
        _ = await ordinaryProducer.ProduceAsync(Partition.Topic, "key", "following");
        await using var readCommitted = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { IsolationLevel = IsolationLevel.ReadCommitted });
        await using var readUncommitted = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { IsolationLevel = IsolationLevel.ReadUncommitted });
        readCommitted.IncrementalAssign([
            new TopicPartitionOffset(Partition.Topic, Partition.Partition, 0)
        ]);
        readUncommitted.IncrementalAssign([
            new TopicPartitionOffset(Partition.Topic, Partition.Partition, 0)
        ]);

        await Assert.That(readCommitted.GetCurrentLag(Partition)).IsEqualTo(0);
        await Assert.That(await readCommitted.QueryCurrentLagAsync(Partition)).IsEqualTo(0);
        await Assert.That(readUncommitted.GetCurrentLag(Partition)).IsEqualTo(2);

        await transaction.CommitAsync();

        await Assert.That(readCommitted.GetCurrentLag(Partition)).IsEqualTo(3);
    }

    [Test]
    public async Task CurrentLag_ReadCommittedAdvancesPastAbortedTransactionTail()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Partition.Topic);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            _ = await transaction.ProduceAsync(Partition.Topic, "key", "aborted");
            await transaction.AbortAsync();
        }

        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { IsolationLevel = IsolationLevel.ReadCommitted });
        consumer.IncrementalAssign([
            new TopicPartitionOffset(Partition.Topic, Partition.Partition, 0)
        ]);

        await Assert.That(consumer.GetCurrentLag(Partition)).IsEqualTo(2);

        using var cancellation = new CancellationTokenSource();
        Task<ConsumeResult<string, string>?> pendingConsume = consumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan, cancellation.Token).AsTask();
        await Assert.That(consumer.GetCurrentLag(Partition)).IsEqualTo(0);
        cancellation.Cancel();
        await Assert.That(async () => await pendingConsume).Throws<OperationCanceledException>();
    }
}
