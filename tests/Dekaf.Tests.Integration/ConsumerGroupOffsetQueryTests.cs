using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;

namespace Dekaf.Tests.Integration;

[Category("Transaction")]
public sealed class ConsumerGroupOffsetQueryTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task CompleteOffsets_RoundTripMetadataEpochAndAbsentCommit(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string group = $"offset-query-{Guid.NewGuid():N}";
        string emptyGroup = $"empty-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await WaitForGroupCoordinatorAsync(admin, emptyGroup, cancellationToken);
        var checkpoint = new TopicPartitionOffset(topic, 0, 42, 0) { Metadata = "resume-checkpoint" };
        await admin.AlterConsumerGroupOffsetsAsync(group, [checkpoint], cancellationToken);
        IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> results = await admin.ListConsumerGroupOffsetsAsync(new Dictionary<string, ListConsumerGroupOffsetsSpec>
        {
            [group] = new() { TopicPartitions = [new(topic, 0), new(topic, 1)] },
            [emptyGroup] = new()
        }, cancellationToken: cancellationToken);
        await Assert.That(results[group].Offsets[new(topic, 0)].Offset).IsEqualTo(checkpoint);
        await Assert.That(results[group].Offsets[new(topic, 1)].Offset).IsNull();
        await Assert.That(results[group].Offsets[new(topic, 1)].ErrorCode).IsEqualTo(Protocol.ErrorCode.None);
        await Assert.That(results[emptyGroup].ErrorCode).IsEqualTo(Protocol.ErrorCode.None);
        await Assert.That(results[emptyGroup].Offsets).IsEmpty();
        IReadOnlyDictionary<TopicPartition, long> legacy = await admin.ListConsumerGroupOffsetsAsync(group, cancellationToken);
        await Assert.That(legacy.Count).IsEqualTo(1);
        await Assert.That(legacy[new(topic, 0)]).IsEqualTo(42);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AlterOffsets_NegativeOffset_ThrowsAndKeepsCommittedOffset(bool detailed, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string group = $"negative-offset-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await admin.AlterConsumerGroupOffsetsAsync(group, [new(topic, 0, 2), new(topic, 1, 3)], cancellationToken);
        TopicPartitionOffset[] offsets = [new(topic, 0, 12), new(topic, 1, -1)];

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            if (detailed)
            {
                await admin.AlterConsumerGroupOffsetsDetailedAsync(group, offsets, cancellationToken: cancellationToken);
            }
            else
            {
                await admin.AlterConsumerGroupOffsetsAsync(group, offsets, cancellationToken);
            }
        });

        IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync(group, cancellationToken);
        await Assert.That(committed.Count).IsEqualTo(2);
        await Assert.That(committed[new(topic, 0)]).IsEqualTo(2);
        await Assert.That(committed[new(topic, 1)]).IsEqualTo(3);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StableOffsets_WaitForPendingTransactionAndObserveCommitOrAbort(bool commit, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"stable-offset-query-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        var before = new TopicPartitionOffset(topic, 0, 5, 0) { Metadata = "before" };
        var after = new TopicPartitionOffset(topic, 0, 9, 0) { Metadata = "transaction" };
        await admin.AlterConsumerGroupOffsetsAsync(group, [before], cancellationToken);
        await using Producer.IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"offset-query-txn-{Guid.NewGuid():N}")
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        await using Producer.ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([after], group, cancellationToken);

        var specs = new Dictionary<string, ListConsumerGroupOffsetsSpec>
        {
            [group] = new() { TopicPartitions = [new(topic, 0)] }
        };
        IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> unstable = await admin.ListConsumerGroupOffsetsAsync(specs, cancellationToken: cancellationToken);
        await Assert.That(unstable[group].Offsets[new(topic, 0)].Offset).IsEqualTo(before);
        await Assert.That(async () => await admin.ListConsumerGroupOffsetsAsync(specs,
            new ListConsumerGroupOffsetsOptions { RequireStable = true, TimeoutMs = 250 }, cancellationToken))
            .Throws<KafkaTimeoutException>();

        Task<IReadOnlyDictionary<string, ConsumerGroupOffsetsResult>> pending = admin.ListConsumerGroupOffsetsAsync(specs,
            new ListConsumerGroupOffsetsOptions { RequireStable = true }, cancellationToken).AsTask();
        if (commit)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        else
        {
            await transaction.AbortAsync(cancellationToken);
        }

        IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> stable = await pending;
        await Assert.That(stable[group].Offsets[new(topic, 0)].Offset).IsEqualTo(commit ? after : before);
        await Assert.That(stable[group].Offsets[new(topic, 0)].ErrorCode).IsEqualTo(Protocol.ErrorCode.None);
    }

    [Test]
    public async Task GetCommittedOffsetAsync_OffsetChangedByOtherClients_ReturnsCurrentOffset(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"committed-offset-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        await using IAdminClient admin = Kafka.CreateAdminClient().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await WaitForGroupCoordinatorAsync(admin, group, cancellationToken);
        await using IKafkaConsumer<string, string> committer = await CreateManualCommitConsumerAsync(group, cancellationToken);
        await using IKafkaConsumer<string, string> reader = await CreateManualCommitConsumerAsync(group, cancellationToken);

        await committer.CommitAsync([new TopicPartitionOffset(topic, 0, 3)], cancellationToken);
        await Assert.That(await reader.GetCommittedOffsetAsync(partition, cancellationToken)).IsEqualTo(3);

        await committer.CommitAsync([new TopicPartitionOffset(topic, 0, 7)], cancellationToken);
        await Assert.That(await reader.GetCommittedOffsetAsync(partition, cancellationToken)).IsEqualTo(7);

        await using Producer.IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"committed-offset-txn-{Guid.NewGuid():N}")
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        await using (Producer.ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(topic, 0, 9)], group, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await Assert.That(await reader.GetCommittedOffsetAsync(partition, cancellationToken)).IsEqualTo(9);

        await admin.AlterConsumerGroupOffsetsAsync(group, [new TopicPartitionOffset(topic, 0, 1)], cancellationToken);
        await Assert.That(await reader.GetCommittedOffsetAsync(partition, cancellationToken)).IsEqualTo(1);
    }

    private ValueTask<IKafkaConsumer<string, string>> CreateManualCommitConsumerAsync(
        string group,
        CancellationToken cancellationToken)
    {
        return Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .BuildAsync(cancellationToken);
    }
}
