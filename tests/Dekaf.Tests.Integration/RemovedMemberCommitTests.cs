using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Commits of a member that the admin client removed. <c>InMemoryRemovedMemberCommitTests</c> in the unit tests
/// covers the same cases for the in-memory consumer.
/// </summary>
[Category("Admin")]
public class RemovedMemberCommitTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CommitAfterRemoval_IsRejectedUntilConsumerRejoins(bool hasOtherMember)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string group = $"removed-commit-{Guid.NewGuid():N}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var listener = new MembershipListener();
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await ProduceAsync(topic, deadline.Token);
        await using IKafkaConsumer<string, string> removed = await BuildConsumerAsync(group, OffsetCommitMode.Manual, listener);
        await using IKafkaConsumer<string, string> other = await BuildConsumerAsync(group, OffsetCommitMode.Manual);
        removed.Subscribe(topic);
        if (hasOtherMember)
        {
            other.Subscribe(topic);
            await WaitForSharedAssignmentAsync(removed, other, deadline.Token);
        }

        // Read again from the start, so the consumer has a record to commit whatever it read before.
        removed.SeekToBeginning([.. removed.Assignment]);
        ConsumeResult<string, string> record =
            (await removed.ConsumeOneAsync(TimeSpan.FromSeconds(30), deadline.Token))!.Value;
        TopicPartitionOffset[] offsets = [new TopicPartitionOffset(topic, record.Partition, 1)];

        await RemoveAsync(admin, group, removed, deadline.Token);

        // The outcome depends on whether a heartbeat has already reported the removal. It is
        // UnknownMemberId from the broker before that, and FencedMemberEpoch from the client after it.
        GroupException? immediate = await Assert.That(async () =>
            await removed.CommitAsync(offsets, deadline.Token)).Throws<GroupException>();
        await Assert.That(immediate!.ErrorCode is ErrorCode.UnknownMemberId or ErrorCode.FencedMemberEpoch).IsTrue();
        await Assert.That(immediate.IsRetriable).IsFalse();

        // A heartbeat reports the removal and the member gives up its partitions at once. The
        // consumer reports the loss in its next read, before it rejoins.
        await WaitForConditionAsync(
            () => ConsumerInternals.CoordinatorAssignment(removed).Count == 0,
            TimeSpan.FromSeconds(60),
            description: "a heartbeat to report the removal");
        GroupException? afterLoss = await Assert.That(async () =>
            await removed.CommitAsync(offsets, deadline.Token)).Throws<GroupException>();
        await Assert.That(afterLoss!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);

        // The stored offsets were discarded with the partitions, so this commits nothing.
        await removed.CommitAsync(deadline.Token);
        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(group, deadline.Token))
            .ContainsKey(new TopicPartition(topic, record.Partition))).IsFalse();

        // The next polls report the loss and rejoin the group. Assignment keeps the lost partitions until
        // then, so wait for the assignment callback that follows the loss, then poll once more to apply it.
        bool rejoined;
        do
        {
            rejoined = listener.Rejoined.IsCompleted;
            await removed.ConsumeOneAsync(TimeSpan.FromMilliseconds(200), deadline.Token);
            if (hasOtherMember)
            {
                await other.ConsumeOneAsync(TimeSpan.FromMilliseconds(200), deadline.Token);
            }
        }
        while (!rejoined);

        TopicPartition owned = removed.Assignment.First();
        await removed.CommitAsync([new TopicPartitionOffset(topic, owned.Partition, 1)], deadline.Token);
        await Assert.That((await admin.ListConsumerGroupOffsetsAsync(group, deadline.Token))[owned]).IsEqualTo(1);
    }

    [Test]
    public async Task CloseAfterRemoval_DoesNotCommit()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"removed-close-{Guid.NewGuid():N}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        await ProduceAsync(topic, deadline.Token);
        await using IKafkaConsumer<string, string> removed = await BuildConsumerAsync(group, OffsetCommitMode.Auto);
        removed.Subscribe(topic);

        // The second record proves the first, so the close has an offset to commit.
        await Assert.That(await removed.ConsumeOneAsync(TimeSpan.FromSeconds(60), deadline.Token)).IsNotNull();
        await Assert.That(await removed.ConsumeOneAsync(TimeSpan.FromSeconds(30), deadline.Token)).IsNotNull();
        await RemoveAsync(admin, group, removed, deadline.Token);

        await removed.CloseAsync(deadline.Token);

        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(group, deadline.Token)).IsEmpty();
    }

    private async Task ProduceAsync(string topic, CancellationToken cancellationToken)
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
        int partitions = (await producer.GetPartitionsForAsync(topic, cancellationToken)).Count;
        for (int index = 0; index < 2 * partitions; index++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = index % partitions,
                Key = "key",
                Value = "value"
            }, cancellationToken);
        }
    }

    private async ValueTask<IKafkaConsumer<string, string>> BuildConsumerAsync(
        string group,
        OffsetCommitMode mode,
        IRebalanceListener? listener = null)
    {
        // The long interval leaves the close as the only automatic commit.
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(mode)
            .WithAutoCommitInterval(TimeSpan.FromMinutes(5));
        if (listener is not null)
        {
            builder = builder.WithRebalanceListener(listener);
        }

        return await builder.BuildAsync();
    }

    private static async Task WaitForSharedAssignmentAsync(
        IKafkaConsumer<string, string> first,
        IKafkaConsumer<string, string> second,
        CancellationToken cancellationToken)
    {
        while (first.Assignment.Count != 1 || second.Assignment.Count != 1)
        {
            await first.ConsumeOneAsync(TimeSpan.FromMilliseconds(200), cancellationToken);
            await second.ConsumeOneAsync(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    private static async Task RemoveAsync(
        IAdminClient admin,
        string group,
        IKafkaConsumer<string, string> consumer,
        CancellationToken cancellationToken)
    {
        RemoveMembersFromConsumerGroupResult removal = await admin.RemoveMembersFromConsumerGroupAsync(
            group,
            new ConsumerGroupMemberRemovalOptions
            {
                Members = [new ConsumerGroupMemberIdentity { MemberId = consumer.MemberId }]
            },
            cancellationToken);
        await Assert.That(removal.Succeeded).IsTrue();
    }

    private sealed class MembershipListener : IRebalanceListener
    {
        private readonly TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _rejoined = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Lost => _lost.Task;

        public Task Rejoined => _rejoined.Task;

        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            if (_lost.Task.IsCompleted && partitions.Any())
            {
                _rejoined.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            _lost.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
