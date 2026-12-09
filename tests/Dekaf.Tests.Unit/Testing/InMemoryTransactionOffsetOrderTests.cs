using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

// TransactionOffsetOrderTests checks the same results against a broker.
public sealed class InMemoryTransactionOffsetOrderTests
{
    private const string Topic = "orders";
    private const string Group = "workers";
    private static readonly TopicPartition s_partition = new(Topic, 0);

    [Test]
    [Arguments("admin")]
    [Arguments("detailed")]
    [Arguments("streams")]
    [Arguments("consumer")]
    public async Task Commit_KeepsOffsetCommittedAfterSend(string committer)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([Offset(3), new TopicPartitionOffset(Topic, 1, 7)], Group);

        switch (committer)
        {
            case "admin":
                await admin.AlterConsumerGroupOffsetsAsync(Group, [Offset(5)]);
                break;
            case "detailed":
                await admin.AlterConsumerGroupOffsetsDetailedAsync(Group, [Offset(5)]);
                break;
            case "streams":
                await admin.AlterStreamsGroupOffsetsAsync(Group, [Offset(5)]);
                break;
            default:
                await using (var consumer = new InMemoryConsumer<string, string>(
                    cluster, new InMemoryConsumerOptions { GroupId = Group }))
                {
                    consumer.Assign(s_partition);
                    await consumer.CommitAsync([Offset(5)]);
                }

                break;
        }

        // The transaction is still open, so its offset is still pending.
        await Assert.That(async () => await admin.ListConsumerGroupOffsetsAsync(
                new Dictionary<string, ListConsumerGroupOffsetsSpec> { [Group] = new() { TopicPartitions = [s_partition] } },
                new ListConsumerGroupOffsetsOptions { RequireStable = true, TimeoutMs = 50 }))
            .Throws<KafkaTimeoutException>();
        await transaction.CommitAsync();

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(offsets[s_partition]).IsEqualTo(5);
        await Assert.That(offsets[new TopicPartition(Topic, 1)]).IsEqualTo(7);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Commit_ReplacesOffsetCommittedBeforeLastSend(bool sendBefore)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        if (sendBefore)
        {
            await transaction.SendOffsetsToTransactionAsync([Offset(2)], Group);
        }

        await admin.AlterConsumerGroupOffsetsAsync(Group, [Offset(5)]);
        await transaction.SendOffsetsToTransactionAsync([Offset(3)], Group);
        await transaction.CommitAsync();

        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(Group))[s_partition]).IsEqualTo(3);
    }

    [Test]
    [Arguments(true, true, 3)]
    [Arguments(false, true, 3)]
    [Arguments(true, false, 5)]
    [Arguments(false, false, 5)]
    public async Task TwoTransactions_OffsetSentLastWins(bool firstEndsFirst, bool commitSecond, long expected)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> firstProducer = await CreateProducerAsync(cluster);
        await using InMemoryProducer<string, string> secondProducer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> first = firstProducer.BeginTransaction();
        await using ITransaction<string, string> second = secondProducer.BeginTransaction();
        await first.SendOffsetsToTransactionAsync([Offset(5)], Group);
        await second.SendOffsetsToTransactionAsync([Offset(3)], Group);

        if (firstEndsFirst)
        {
            await first.CommitAsync();
            await EndAsync(second, commitSecond);
        }
        else
        {
            await EndAsync(second, commitSecond);
            await first.CommitAsync();
        }

        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(Group))[s_partition]).IsEqualTo(expected);
    }

    [Test]
    public async Task Commit_IgnoresLaterOffsetOfAnotherGroup()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([Offset(3)], Group);
        await admin.AlterConsumerGroupOffsetsAsync("other-group", [Offset(5)]);
        await transaction.CommitAsync();

        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(Group))[s_partition]).IsEqualTo(3);
        await Assert.That((await admin.ListConsumerGroupOffsetsAsync("other-group"))[s_partition]).IsEqualTo(5);
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, true)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    public async Task SendOffsets_NegativeOffset_ThrowsAndStagesNothing(bool withMetadata, bool mixed, bool commit)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterConsumerGroupOffsetsAsync(Group, [Offset(2), new TopicPartitionOffset(Topic, 1, 2)]);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(Topic, "key", "value");
        TopicPartitionOffset[] offsets = mixed ? [new TopicPartitionOffset(Topic, 1, 4), Offset(-1)] : [Offset(-1)];

        await Assert.That(async () => await (withMetadata
                ? transaction.SendOffsetsToTransactionAsync(
                    offsets,
                    new ConsumerGroupMetadata { GroupId = Group, GenerationId = -1, MemberId = string.Empty })
                : transaction.SendOffsetsToTransactionAsync(offsets, Group)))
            .Throws<ArgumentOutOfRangeException>();
        await EndAsync(transaction, commit);

        IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync(Group);
        await Assert.That(committed[s_partition]).IsEqualTo(2);
        await Assert.That(committed[new TopicPartition(Topic, 1)]).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Commit_AfterOnlyRejectedOffsets_MustAbort(bool withMetadata)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await Assert.That(async () => await (withMetadata
                ? transaction.SendOffsetsToTransactionAsync(
                    [Offset(-1)],
                    new ConsumerGroupMetadata { GroupId = Group, GenerationId = -1, MemberId = string.Empty })
                : transaction.SendOffsetsToTransactionAsync([Offset(-1)], Group)))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(async () => await transaction.CommitAsync()).Throws<AbortableTransactionException>();
        await transaction.AbortAsync();
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, 2);
        return cluster;
    }

    private static async Task<InMemoryProducer<string, string>> CreateProducerAsync(InMemoryKafkaCluster cluster)
    {
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        return producer;
    }

    private static ValueTask EndAsync(ITransaction<string, string> transaction, bool commit)
    {
        return commit ? transaction.CommitAsync() : transaction.AbortAsync();
    }

    private static TopicPartitionOffset Offset(long offset)
    {
        return new TopicPartitionOffset(Topic, 0, offset);
    }
}
