using Dekaf.Admin;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryConsumerGroupLagTests
{
    [Test]
    public async Task Lag_UsesIsolationLevelForTheEndOffset()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = "orders", Partition = 0, Key = "k", Value = "v" });
        }

        await using var transactional = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "writer" });
        await transactional.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = transactional.BeginTransaction();
        await transaction.ProduceAsync(new ProducerMessage<string, string> { Topic = "orders", Partition = 0, Key = "k", Value = "open" });
        await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = "orders", Partition = 0, Key = "k", Value = "v" });

        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync("group", [new("orders", 0, 2)]);
        IAdminClient client = admin;

        ConsumerGroupLagResult uncommitted = await client.ListConsumerGroupLagAsync("group");
        ConsumerGroupLagResult committed = await client.ListConsumerGroupLagAsync("group",
            new ListConsumerGroupLagOptions { IsolationLevel = IsolationLevel.ReadCommitted });

        await Assert.That(uncommitted.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(uncommitted.Partitions.Keys).IsEquivalentTo([new TopicPartition("orders", 0)]);
        ConsumerGroupPartitionLag partition = uncommitted.Partitions[new("orders", 0)];
        await Assert.That(partition.CommittedOffset).IsEqualTo(2);
        await Assert.That(partition.EndOffset).IsEqualTo(7);
        await Assert.That(partition.Lag).IsEqualTo(5);
        // The open transaction holds the last stable offset at its first record.
        await Assert.That(committed.Partitions[new("orders", 0)].EndOffset).IsEqualTo(5);
        await Assert.That(committed.Partitions[new("orders", 0)].Lag).IsEqualTo(3);
    }

    [Test]
    public async Task Lag_ReportsUncommittedSelectedPartitionsAndDeletedTopicsPerPartition()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        cluster.CreateTopic("removed");
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = "orders", Partition = 1, Key = "k", Value = "v" });
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync("group", [new("orders", 0, 0), new("removed", 0, 4)]);
        cluster.DeleteTopic("removed");

        IReadOnlyDictionary<string, ConsumerGroupLagResult> results = await admin.ListConsumerGroupLagAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec>
            {
                ["group"] = new() { TopicPartitions = [new("orders", 0), new("orders", 1), new("removed", 0)] },
                ["missing"] = new()
            });

        ConsumerGroupLagResult group = results["group"];
        await Assert.That(group.Partitions[new("orders", 0)].Lag).IsEqualTo(0);
        ConsumerGroupPartitionLag uncommitted = group.Partitions[new("orders", 1)];
        await Assert.That(uncommitted.CommittedOffset).IsNull();
        await Assert.That(uncommitted.EndOffset).IsEqualTo(1);
        await Assert.That(uncommitted.Lag).IsNull();
        ConsumerGroupPartitionLag deleted = group.Partitions[new("removed", 0)];
        await Assert.That(deleted.ErrorCode).IsNotEqualTo(ErrorCode.None);
        await Assert.That(deleted.EndOffset).IsNull();
        await Assert.That(deleted.Lag).IsNull();
        await Assert.That(results["missing"].Partitions).IsEmpty();
    }

    [Test]
    public async Task Lag_ReportsTopicDeletedDuringEndOffsetLookupPerPartition()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        cluster.CreateTopic("removed");
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = "orders", Partition = 0, Key = "k", Value = "v" });
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync("group", [new("orders", 0, 0), new("removed", 0, 0)]);
        // The committed-offset fetch has no topic scope, so the barrier pauses the end-offset lookup.
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.Admin, topic: "removed"));
        IAdminClient client = admin;

        Task<ConsumerGroupLagResult> pending = client.ListConsumerGroupLagAsync("group").AsTask();
        await barrier.WaitUntilEnteredAsync();
        cluster.DeleteTopic("removed");
        await Assert.That(barrier.Release()).IsTrue();
        ConsumerGroupLagResult result = await pending;

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.Partitions[new("orders", 0)].Lag).IsEqualTo(1);
        ConsumerGroupPartitionLag deleted = result.Partitions[new("removed", 0)];
        await Assert.That(deleted.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(deleted.EndOffset).IsNull();
        await Assert.That(deleted.Lag).IsNull();
    }
}
