using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Networking;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
[SupportsKafka(400)]
public sealed class ConsumerHeartbeatCallbackIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Timeout(120_000)]
    public async Task RevocationLongerThanSessionTimeout_RetainsMembershipAndOwnership(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"slow-revoke-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).Build();
        var resource = new ConfigResource { Type = ConfigResourceType.Group, Name = groupId };
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [resource] =
            [
                ConfigAlter.Set("consumer.session.timeout.ms", "6000"),
                ConfigAlter.Set("consumer.heartbeat.interval.ms", "1000")
            ]
        }, cancellationToken: cancellationToken);
        await Assert.That(async () =>
        {
            IReadOnlyList<ConfigEntry> configs = (await admin.DescribeConfigsAsync([resource], cancellationToken: cancellationToken))[resource];
            return configs.Single(entry => entry.Name == "consumer.session.timeout.ms").Value;
        }).Eventually(value => value.IsEqualTo("6000"), TimeSpan.FromSeconds(15));

        await using var pool = new ConnectionPool("slow-revoke-test", new ConnectionOptions());
        await using var metadata = new MetadataManager(pool, [KafkaContainer.BootstrapServers]);
        await metadata.InitializeAsync(cancellationToken);
        var listener = new BlockingRevocationListener();
        var options = new ConsumerOptions
        {
            BootstrapServers = [KafkaContainer.BootstrapServers],
            GroupId = groupId,
            SessionTimeoutMs = 6000,
            RebalanceTimeoutMs = 60_000,
            RebalanceListener = listener
        };
        await using var first = new ConsumerCoordinator(options, pool, metadata);
        await using var second = new ConsumerCoordinator(new ConsumerOptions
        {
            BootstrapServers = options.BootstrapServers,
            GroupId = groupId,
            SessionTimeoutMs = 6000,
            RebalanceTimeoutMs = 60_000
        }, pool, metadata);
        // Callbacks run only inside a read; these loops sync the group as each member's reads would.
        using var stopReading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var topics = new HashSet<string> { topic };
        Task firstReads = Task.CompletedTask;
        Task secondReads = Task.CompletedTask;
        try
        {
            await first.EnsureActiveGroupAsync(topics, cancellationToken);
            firstReads = SyncUntilStoppedAsync(first, topics, stopReading.Token);
            await Assert.That(() => first.Assignment.Count)
                .Eventually(count => count.IsEqualTo(2), TimeSpan.FromSeconds(30));
            string? memberId = first.MemberId;
            await second.EnsureActiveGroupAsync(topics, cancellationToken);
            secondReads = SyncUntilStoppedAsync(second, topics, stopReading.Token);
            await listener.Entered.Task.WaitAsync(cancellationToken);

            // Deliberately span two broker session timeouts while the revocation is blocked.
            await Task.Delay(TimeSpan.FromSeconds(12), cancellationToken);
            GroupDescription group = (await admin.DescribeConsumerGroupsAsync([groupId], cancellationToken))[groupId];
            MemberDescription member = group.Members.Single(member => member.MemberId == memberId);
            // Brokers before 4.3 omit partitions pending revocation from the described assignment,
            // so check that the member kept a broker assignment and that none of it moved yet.
            await Assert.That(member.Assignment).IsNotEmpty();
            MemberDescription joining = group.Members.Single(member => member.MemberId == second.MemberId);
            await Assert.That(joining.Assignment ?? []).IsEmpty();
            await Assert.That(first.State).IsEqualTo(CoordinatorState.Stable);
            await Assert.That(listener.LostCount).IsEqualTo(0);
            await Assert.That(second.Assignment).IsEmpty();

            listener.Release.TrySetResult();
            await Assert.That(() => second.Assignment.Count)
                .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(30));
            await Assert.That(first.Assignment).Count().IsEqualTo(1);
            await Assert.That(first.MemberId).IsEqualTo(memberId);
            await Assert.That(listener.LostCount).IsEqualTo(0);
        }
        finally
        {
            listener.Release.TrySetResult();
            await stopReading.CancelAsync();
            await firstReads.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await secondReads.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await first.LeaveGroupAsync(cancellationToken);
            await second.LeaveGroupAsync(cancellationToken);
        }
    }

    private static async Task SyncUntilStoppedAsync(
        ConsumerCoordinator coordinator,
        HashSet<string> topics,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await coordinator.EnsureActiveGroupAsync(topics, cancellationToken);
            await Task.Delay(100, cancellationToken);
        }
    }

    private sealed class BlockingRevocationListener : IRebalanceListener
    {
        public TaskCompletionSource Entered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lostCount;
        public int LostCount => Volatile.Read(ref _lostCount);

        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lostCount);
            return ValueTask.CompletedTask;
        }
    }
}
