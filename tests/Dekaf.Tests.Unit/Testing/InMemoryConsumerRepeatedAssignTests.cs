using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// A manually assigned partition that stays assigned keeps its state, as in <c>KafkaConsumer</c>.
/// </summary>
public sealed class InMemoryConsumerRepeatedAssignTests
{
    private const string Topic = "orders";
    private const string Group = "workers";
    private static readonly TopicPartition s_first = new(Topic, 0);
    private static readonly TopicPartition s_second = new(Topic, 1);

    [Test]
    [MatrixDataSource]
    public async Task RepeatedAssignment_KeepsPositionAndPause(
        [Matrix(AutoOffsetReset.Earliest, AutoOffsetReset.Latest, AutoOffsetReset.None)] AutoOffsetReset reset,
        [Matrix(false, true)] bool incremental,
        [Matrix(false, true)] bool grouped)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, reset, grouped ? Group : null);
        consumer.Assign(s_first);
        consumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        consumer.Pause(s_first);

        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, -1)]);
        }
        else
        {
            consumer.Assign(s_first);
        }

        await Assert.That(consumer.GetPosition(s_first)).IsEqualTo(1);
        await Assert.That(consumer.Paused.Contains(s_first)).IsTrue();
        consumer.Resume(s_first);
        ConsumeResult<string, string>? next = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await Assert.That(next!.Value.Offset).IsEqualTo(1);
    }

    [Test]
    [Arguments(AutoOffsetReset.Earliest, 0L)]
    [Arguments(AutoOffsetReset.Latest, 2L)]
    [Arguments(AutoOffsetReset.None, null)]
    public async Task Assign_AddedPartitionStartsFromReset_AndRemovedPartitionLosesItsState(
        AutoOffsetReset reset, long? expectedStart)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, reset, Group);
        consumer.Assign(s_first);
        consumer.Seek(new TopicPartitionOffset(Topic, 0, 1));
        consumer.Pause(s_first);

        consumer.Assign(s_first, s_second);

        await Assert.That(consumer.GetPosition(s_first)).IsEqualTo(1);
        await Assert.That(consumer.GetPosition(s_second)).IsEqualTo(expectedStart);

        consumer.Assign(s_second);

        await Assert.That(consumer.GetPosition(s_first)).IsNull();
        await Assert.That(consumer.Paused).IsEmpty();

        consumer.Assign(s_first, s_second);

        await Assert.That(consumer.GetPosition(s_first)).IsEqualTo(expectedStart);
        await Assert.That(consumer.Paused).IsEmpty();
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsNull();
    }

    [Test]
    public async Task Assign_KeepsStoredOffsetOnlyOfThePartitionThatStaysAssigned()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, AutoOffsetReset.Earliest, Group);
        consumer.Assign(s_first, s_second);
        consumer.StoreOffset(new TopicPartitionOffset(Topic, 0, 1));
        consumer.StoreOffset(new TopicPartitionOffset(Topic, 1, 1));

        consumer.Assign(s_first);
        await consumer.CommitAsync();

        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsEqualTo(1);
        await Assert.That(cluster.GetCommittedOffset(Group, s_second)).IsNull();
    }

    [Test]
    [Arguments(false, null)]
    [Arguments(true, 1L)]
    public async Task RepeatedAssignment_OnlyIncrementalAssignKeepsTheUnprovenRecordCommittable(
        bool incremental, long? expectedCommit)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(
            cluster, AutoOffsetReset.Earliest, Group, OffsetStoreTiming.AfterProcessing);
        consumer.Assign(s_first);
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);

        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, -1)]);
        }
        else
        {
            consumer.Assign(s_first);
        }

        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsEqualTo(expectedCommit);
        await Assert.That(consumer.GetPosition(s_first)).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, null, 0L)]
    [Arguments(true, 2L, 2L)]
    public async Task RepeatedAssignment_DuringABatch_OnlyIncrementalAssignKeepsTheBatchProgress(
        bool incremental, long? expectedCommit, long expectedPosition)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(
            cluster, AutoOffsetReset.Earliest, Group, OffsetStoreTiming.AfterProcessing);
        consumer.Assign(s_first);
        await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync())
        {
            foreach (ConsumeResult<string, string> _ in batch)
            {
            }

            if (incremental)
            {
                consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, -1)]);
            }
            else
            {
                consumer.Assign(s_first);
            }

            await consumer.CommitAsync();
            break;
        }

        await Assert.That(cluster.GetCommittedOffset(Group, s_first)).IsEqualTo(expectedCommit);
        await Assert.That(consumer.GetPosition(s_first)).IsEqualTo(expectedPosition);
    }

    [Test]
    public async Task IncrementalAssign_WithExplicitOffset_MovesAssignedPartition()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, AutoOffsetReset.Earliest, null);
        consumer.Assign(s_first);
        _ = await consumer.ConsumeOneAsync(TimeSpan.Zero);

        // The entry without an offset does not undo the explicit one.
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0), new TopicPartitionOffset(Topic, 0, -1)]);

        await Assert.That(consumer.GetPosition(s_first)).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedAssignment_WithoutAPosition_UsesAnOffsetCommittedSince(bool incremental)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, AutoOffsetReset.None, Group);
        consumer.Assign(s_first);
        await Assert.That(consumer.GetPosition(s_first)).IsNull();
        await consumer.CommitAsync([new TopicPartitionOffset(Topic, 0, 1)]);

        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, -1)]);
        }
        else
        {
            consumer.Assign(s_first);
        }

        await Assert.That(consumer.GetPosition(s_first)).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedAssignment_AfterAnotherMemberOwnedThePartition_UsesItsCommit(bool incremental)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(
            cluster, AutoOffsetReset.Earliest, Group, memberId: "a");
        consumer.Assign(s_first, s_second);
        consumer.StoreOffset(new TopicPartitionOffset(Topic, 1, 1));
        consumer.Pause(s_second);
        await using InMemoryConsumer<string, string> other = CreateConsumer(
            cluster, AutoOffsetReset.Earliest, Group, memberId: "b");
        other.Assign(s_first, s_second);
        await Assert.That(other.Assignment.Contains(s_second)).IsTrue();
        await other.CommitAsync([new TopicPartitionOffset(Topic, 1, 2)]);
        other.Unassign();

        // The consumer has not observed the loss yet.
        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 1, -1)]);
        }
        else
        {
            consumer.Assign(s_first, s_second);
        }

        await Assert.That(consumer.GetPosition(s_second)).IsEqualTo(2);
        await Assert.That(consumer.Paused).IsEmpty();
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffset(Group, s_second)).IsEqualTo(2);
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, 2);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int partition = 0; partition < 2; partition++)
        {
            for (int record = 0; record < 2; record++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = Topic,
                    Partition = partition,
                    Key = "key",
                    Value = $"record-{record}"
                });
            }
        }

        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        AutoOffsetReset reset,
        string? groupId,
        OffsetStoreTiming timing = OffsetStoreTiming.OnDelivery,
        string? memberId = null)
    {
        return new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
        {
            GroupId = groupId,
            MemberId = memberId,
            AutoOffsetReset = reset,
            OffsetCommitMode = OffsetCommitMode.Manual,
            OffsetStoreTiming = timing
        });
    }
}
