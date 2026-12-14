using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Integration;

[Category("Resilience")]
public sealed class TopicRecreationIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private static readonly TimeSpan s_metadataMaxAge = TimeSpan.FromSeconds(1);

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [SupportsKafka(420)]
    [Timeout(120_000)]
    public async Task ShareAcknowledgement_HeldRecordCannotAcceptRecreatedTopic(bool commit, bool acknowledgeReplacement, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        ShareAcknowledgementCommitResult[]? outcomes = null;
        string group = $"share-recreated-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> initialProducer = await CreateProducerAsync(cancellationToken);
        await ProduceAsync(initialProducer, topic, 0, "original", cancellationToken);
        await using IKafkaShareConsumer<string, string> consumer = await CreateShareConsumerAsync();
        ShareConsumeResult<string, string> original = await ReadOneAsync(consumer);
        await Assert.That(original.Value).IsEqualTo("original");

        consumer.Unsubscribe();
        Guid oldId = await GetTopicIdAsync(admin, topic, cancellationToken);
        Guid replacementId = await RecreateTopicAsync(admin, topic, oldId, 1, cancellationToken);
        await using IKafkaProducer<string, string> newProducer = await CreateProducerAsync(cancellationToken);
        await ProduceAsync(newProducer, topic, 0, "replacement", cancellationToken);
        consumer.Subscribe(topic);
        ShareConsumeResult<string, string> replacement = await ReadOneAsync(consumer);
        await Assert.That(replacement.Value).IsEqualTo("replacement");
        await Assert.That(replacement.Offset).IsEqualTo(original.Offset);

        if (acknowledgeReplacement)
        {
            consumer.Acknowledge(replacement);
        }

        consumer.Acknowledge(original, AcknowledgeType.Accept);
        if (commit)
        {
            KafkaException? error = await Assert.That(async () => await consumer.CommitAsync(cancellationToken)).Throws<KafkaException>();
            await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.InvalidRecordState);
        }

        if (acknowledgeReplacement)
        {
            await Assert.That(outcomes!).Count().IsEqualTo(2);
            await Assert.That(outcomes!.Single(result => result.TopicId == replacementId).Succeeded).IsTrue();
            await Assert.That(((KafkaException)outcomes!.Single(result => result.TopicId == oldId).Exception!).ErrorCode)
                .IsEqualTo(ErrorCode.InvalidRecordState);
            await ProduceAsync(newProducer, topic, 0, "next", cancellationToken);
        }

        consumer.Unsubscribe();
        await consumer.CloseAsync(cancellationToken);

        await using IKafkaShareConsumer<string, string> nextMember = await CreateShareConsumerAsync();
        ShareConsumeResult<string, string> redelivered = await ReadOneAsync(nextMember);
        if (acknowledgeReplacement)
        {
            await Assert.That(redelivered.Value).IsEqualTo("next");
            return;
        }

        await Assert.That(redelivered.Value).IsEqualTo("replacement");
        await Assert.That(redelivered.Offset).IsEqualTo(replacement.Offset);
        await Assert.That(redelivered.DeliveryCount).IsGreaterThan(replacement.DeliveryCount);

        ValueTask<IKafkaShareConsumer<string, string>> CreateShareConsumerAsync()
        {
            return Kafka.CreateShareConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(group)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
                .WithAcknowledgementCommitCallback(results => outcomes = results.ToArray())
                .SubscribeTo(topic).BuildAsync(cancellationToken);
        }

        async Task<ShareConsumeResult<string, string>> ReadOneAsync(IKafkaShareConsumer<string, string> member)
        {
            await using IAsyncEnumerator<ShareConsumeResult<string, string>> records =
                member.PollAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            await Assert.That(await records.MoveNextAsync()).IsTrue();
            return records.Current;
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task ExplicitCommit_UnsubscribedTopicRecreated_UsesReplacementId(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string subscription = await KafkaContainer.CreateTestTopicAsync();
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"recreated-offset-{Guid.NewGuid():N}")
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithMetadataMaxAge(TimeSpan.FromHours(1))
            .SubscribeTo(subscription)
            .BuildAsync(cancellationToken);

        await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 1)], cancellationToken);
        Guid oldId = await GetTopicIdAsync(admin, topic, cancellationToken);
        await RecreateTopicAsync(admin, topic, oldId, partitions: 1, cancellationToken);

        await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 2)], cancellationToken);
        var partition = new TopicPartition(topic, 0);
        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> offsets = await consumer.GetCommittedOffsetsAsync([partition], cancellationToken);
        await Assert.That(offsets[partition].Offset).IsEqualTo(2);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Producer_TopicRecreated_RefreshesTopicIdAndContinues(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);

        await ProduceAsync(producer, topic, partition: 0, "old", cancellationToken).ConfigureAwait(false);
        Guid oldTopicId = await GetTopicIdAsync(admin, topic, cancellationToken).ConfigureAwait(false);
        Guid newTopicId = await RecreateTopicAsync(
            admin,
            topic,
            oldTopicId,
            partitions: 1,
            cancellationToken).ConfigureAwait(false);

        await ProduceAsync(producer, topic, partition: 0, "new-0", cancellationToken).ConfigureAwait(false);
        await ProduceAsync(producer, topic, partition: 0, "new-1", cancellationToken).ConfigureAwait(false);

        await using IKafkaConsumer<string, string> verifier = await CreateAssignedConsumerAsync(topic, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<ConsumeResult<string, string>> records = await ConsumeCountAsync(verifier, count: 2, cancellationToken).ConfigureAwait(false);

        await Assert.That(newTopicId).IsNotEqualTo(oldTopicId);
        await Assert.That(records.Select(static record => record.Value)).IsEquivalentTo(["new-0", "new-1"], StringComparer.Ordinal);
        await Assert.That(records.Select(static record => record.Offset)).IsEquivalentTo([0L, 1L], EqualityComparer<long>.Default);
    }

    [Test]
    [Timeout(120_000)]
    public async Task UnassignedWatermarkQuery_TopicRecreated_ReplacesRetainedOffsets(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        var partition = new TopicPartition(topic, 0);
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> initialProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
        await ProduceAsync(initialProducer, topic, partition: 0, "old-0", cancellationToken)
            .ConfigureAwait(false);
        await ProduceAsync(initialProducer, topic, partition: 0, "old-1", cancellationToken)
            .ConfigureAwait(false);
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoCreateTopics(false)
            .WithMetadataMaxAge(TimeSpan.FromMilliseconds(1))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);

        await Assert.That(await consumer.QueryWatermarkOffsetsAsync(partition, cancellationToken))
            .IsEqualTo(new WatermarkOffsets(0, 2));

        Guid oldTopicId = await GetTopicIdAsync(admin, topic, cancellationToken).ConfigureAwait(false);
        _ = await RecreateTopicAsync(admin, topic, oldTopicId, partitions: 1, cancellationToken)
            .ConfigureAwait(false);
        await using IKafkaProducer<string, string> newProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
        await ProduceAsync(newProducer, topic, partition: 0, "new-0", cancellationToken)
            .ConfigureAwait(false);

        await Assert.That(await consumer.QueryWatermarkOffsetsAsync(partition, cancellationToken))
            .IsEqualTo(new WatermarkOffsets(0, 1));
        await Assert.That(consumer.GetWatermarkOffsets(partition))
            .IsEqualTo(new WatermarkOffsets(0, 1));
    }

    [Test]
    [Timeout(120_000)]
    public async Task Consumer_TopicRecreated_AppliesEarliestOffsetReset(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"topic-recreate-earliest-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> initialProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
        await using IKafkaConsumer<string, string> consumer = await CreateGroupConsumerAsync(topic, groupId, cancellationToken)
            .ConfigureAwait(false);

        await ProduceAsync(initialProducer, topic, partition: 0, "old-0", cancellationToken).ConfigureAwait(false);
        await ProduceAsync(initialProducer, topic, partition: 0, "old-1", cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ConsumeResult<string, string>> oldRecords = await ConsumeCountAsync(consumer, count: 2, cancellationToken).ConfigureAwait(false);
        await consumer.CommitAsync([
            new TopicPartitionOffset(topic, partition: 0, offset: 2, leaderEpoch: -1)
        ], cancellationToken).ConfigureAwait(false);

        Guid oldTopicId = await GetTopicIdAsync(admin, topic, cancellationToken).ConfigureAwait(false);
        _ = await RecreateTopicAsync(admin, topic, oldTopicId, partitions: 1, cancellationToken)
            .ConfigureAwait(false);
        await using IKafkaProducer<string, string> newProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
        await ProduceAsync(newProducer, topic, partition: 0, "new-0", cancellationToken).ConfigureAwait(false);
        await ProduceAsync(newProducer, topic, partition: 0, "new-1", cancellationToken).ConfigureAwait(false);

        ConsumeResult<string, string> firstRecreatedRecord = await ConsumeMatchingAsync(
            consumer,
            static record => record.Value.StartsWith("new-", StringComparison.Ordinal),
            cancellationToken).ConfigureAwait(false);

        await Assert.That(oldRecords.Select(static record => record.Value)).IsEquivalentTo(["old-0", "old-1"], StringComparer.Ordinal);
        await Assert.That(firstRecreatedRecord.Value).IsEqualTo("new-0");
        await Assert.That(firstRecreatedRecord.Offset).IsEqualTo(0);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Consumer_TopicRecreated_AppliesLatestOffsetReset(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"topic-recreate-latest-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> initialProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
        var assignments = new AssignmentCountingListener(partition);
        // Without prefetch only this test's own calls apply assignments and resets, so every
        // reset of the recreated partition runs after the records it must skip exist.
        await using IKafkaConsumer<string, string> consumer = await CreateGroupConsumerAsync(
            topic,
            groupId,
            AutoOffsetReset.Latest,
            cancellationToken,
            assignments,
            queuedMinMessages: 1).ConfigureAwait(false);

        await WaitForPositionWithoutRecordsAsync(consumer, partition, expectedPosition: 0, cancellationToken)
            .ConfigureAwait(false);
        await ProduceAsync(initialProducer, topic, partition: 0, "old-0", cancellationToken).ConfigureAwait(false);
        await ProduceAsync(initialProducer, topic, partition: 0, "old-1", cancellationToken).ConfigureAwait(false);
        await ProduceAsync(initialProducer, topic, partition: 0, "old-2", cancellationToken).ConfigureAwait(false);
        _ = await ConsumeCountAsync(consumer, count: 3, cancellationToken).ConfigureAwait(false);
        await consumer.CommitAsync([
            new TopicPartitionOffset(topic, partition: 0, offset: 3, leaderEpoch: -1)
        ], cancellationToken).ConfigureAwait(false);

        consumer.Pause(partition);
        int assignmentsBeforeRecreation = assignments.Count;
        Guid oldTopicId = await GetTopicIdAsync(admin, topic, cancellationToken).ConfigureAwait(false);
        _ = await RecreateTopicAsync(admin, topic, oldTopicId, partitions: 1, cancellationToken)
            .ConfigureAwait(false);
        await using IKafkaProducer<string, string> newProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
        await ProduceAsync(newProducer, topic, partition: 0, "new-before-reset-0", cancellationToken)
            .ConfigureAwait(false);
        await ProduceAsync(newProducer, topic, partition: 0, "new-before-reset-1", cancellationToken)
            .ConfigureAwait(false);
        consumer.Resume(partition);

        // The broker assigns partitions by topic ID, so it revokes the deleted topic's partition
        // and assigns the recreated one. That new assignment resolves "latest" again; a record
        // produced before it is applied would be skipped. Wait until it is applied.
        await WaitForReassignedPositionWithoutRecordsAsync(
            (KafkaConsumer<string, string>)consumer,
            assignments,
            assignmentsBeforeRecreation,
            partition,
            expectedPosition: 2,
            cancellationToken).ConfigureAwait(false);
        await ProduceAsync(newProducer, topic, partition: 0, "new-after-reset", cancellationToken)
            .ConfigureAwait(false);

        ConsumeResult<string, string> firstRecordAfterReset = await ConsumeMatchingAsync(
            consumer,
            static record => record.Value.StartsWith("new-", StringComparison.Ordinal),
            cancellationToken).ConfigureAwait(false);

        await Assert.That(firstRecordAfterReset.Value).IsEqualTo("new-after-reset");
        await Assert.That(firstRecordAfterReset.Offset).IsEqualTo(2);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Consumer_TopicRecreatedWithFewerPartitions_DropsVanishedPartition(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2).ConfigureAwait(false);
        string groupId = $"topic-recreate-shrink-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> initialProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
        await using IKafkaConsumer<string, string> consumer = await CreateGroupConsumerAsync(topic, groupId, cancellationToken)
            .ConfigureAwait(false);

        await ProduceAsync(initialProducer, topic, partition: 0, "old-p0", cancellationToken).ConfigureAwait(false);
        await ProduceAsync(initialProducer, topic, partition: 1, "old-p1", cancellationToken).ConfigureAwait(false);
        _ = await ConsumeCountAsync(consumer, count: 2, cancellationToken).ConfigureAwait(false);

        Guid oldTopicId = await GetTopicIdAsync(admin, topic, cancellationToken).ConfigureAwait(false);
        _ = await RecreateTopicAsync(admin, topic, oldTopicId, partitions: 1, cancellationToken)
            .ConfigureAwait(false);
        await using IKafkaProducer<string, string> newProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
        await ProduceAsync(newProducer, topic, partition: 0, "new-p0", cancellationToken).ConfigureAwait(false);

        ConsumeResult<string, string> recreatedRecord = await ConsumeMatchingAsync(
            consumer,
            static record => record.Value == "new-p0",
            cancellationToken).ConfigureAwait(false);
        await WaitForAssignmentAsync(
            consumer,
            assignment => assignment.Count == 1 && assignment.Contains(new TopicPartition(topic, 0)),
            cancellationToken).ConfigureAwait(false);

        await Assert.That(recreatedRecord.Partition).IsEqualTo(0);
        await Assert.That(recreatedRecord.Offset).IsEqualTo(0);
        await Assert.That(consumer.Assignment).DoesNotContain(new TopicPartition(topic, 1));
    }

    [Test]
    [Timeout(120_000)]
    public async Task Commit_AgainstRecreatedTopic_DoesNotResurrectStaleOffsets(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"topic-recreate-commit-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdminClient();
        await using IKafkaProducer<string, string> initialProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);

        await using (IKafkaConsumer<string, string> consumer = await CreateGroupConsumerAsync(topic, groupId, cancellationToken)
            .ConfigureAwait(false))
        {
            await ProduceAsync(initialProducer, topic, partition: 0, "old-0", cancellationToken)
                .ConfigureAwait(false);
            await ProduceAsync(initialProducer, topic, partition: 0, "old-1", cancellationToken)
                .ConfigureAwait(false);
            _ = await ConsumeCountAsync(consumer, count: 2, cancellationToken).ConfigureAwait(false);
            await consumer.CommitAsync([
                new TopicPartitionOffset(topic, partition: 0, offset: 2, leaderEpoch: -1)
            ], cancellationToken).ConfigureAwait(false);

            Guid oldTopicId = await GetTopicIdAsync(admin, topic, cancellationToken).ConfigureAwait(false);
            _ = await RecreateTopicAsync(admin, topic, oldTopicId, partitions: 1, cancellationToken)
                .ConfigureAwait(false);
            await using IKafkaProducer<string, string> newProducer = await CreateProducerAsync(cancellationToken).ConfigureAwait(false);
            await ProduceAsync(newProducer, topic, partition: 0, "new-0", cancellationToken)
                .ConfigureAwait(false);

            ConsumeResult<string, string> recreatedRecord = await ConsumeMatchingAsync(
                consumer,
                static record => record.Value == "new-0",
                cancellationToken).ConfigureAwait(false);
            await consumer.CommitAsync([
                new TopicPartitionOffset(
                    topic,
                    partition: 0,
                    offset: recreatedRecord.Offset + 1,
                    leaderEpoch: recreatedRecord.LeaderEpoch ?? -1)
            ], cancellationToken).ConfigureAwait(false);
            await ProduceAsync(newProducer, topic, partition: 0, "new-1", cancellationToken)
                .ConfigureAwait(false);
        }

        await using IKafkaConsumer<string, string> restartedConsumer = await CreateGroupConsumerAsync(topic, groupId, cancellationToken)
            .ConfigureAwait(false);
        ConsumeResult<string, string> resumedRecord = await ConsumeMatchingAsync(
            restartedConsumer,
            static record => record.Value.StartsWith("new-", StringComparison.Ordinal),
            cancellationToken).ConfigureAwait(false);

        await Assert.That(resumedRecord.Value).IsEqualTo("new-1");
        await Assert.That(resumedRecord.Offset).IsEqualTo(1);
    }

    private IAdminClient CreateAdminClient()
    {
        // Only the explicit CreateTopics request should recreate the deleted topic.
        return Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoTopicCreation(false)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
    }

    private async Task<IKafkaProducer<string, string>> CreateProducerAsync(
        CancellationToken cancellationToken)
    {
        return await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoCreateTopics(false)
            .WithMetadataMaxAge(s_metadataMaxAge)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IKafkaConsumer<string, string>> CreateGroupConsumerAsync(
        string topic,
        string groupId,
        CancellationToken cancellationToken)
    {
        return await CreateGroupConsumerAsync(topic, groupId, AutoOffsetReset.Earliest, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IKafkaConsumer<string, string>> CreateGroupConsumerAsync(
        string topic,
        string groupId,
        AutoOffsetReset autoOffsetReset,
        CancellationToken cancellationToken,
        IRebalanceListener? rebalanceListener = null,
        int? queuedMinMessages = null)
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoCreateTopics(false)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(autoOffsetReset)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetStore(false)
            .WithMetadataMaxAge(s_metadataMaxAge)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory());
        if (rebalanceListener is not null)
        {
            builder = builder.WithRebalanceListener(rebalanceListener);
        }

        if (queuedMinMessages is { } minMessages)
        {
            builder = builder.WithQueuedMinMessages(minMessages);
        }

        IKafkaConsumer<string, string> consumer = await builder
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);
        consumer.Subscribe(topic);
        return consumer;
    }

    private async Task<IKafkaConsumer<string, string>> CreateAssignedConsumerAsync(
        string topic,
        CancellationToken cancellationToken)
    {
        IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoCreateTopics(false)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(topic, partition: 0, offset: 0, leaderEpoch: -1)
        ]);
        return consumer;
    }

    private static async Task ProduceAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        int partition,
        string value,
        CancellationToken cancellationToken)
    {
        _ = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = partition,
            Key = value,
            Value = value
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ConsumeResult<string, string>>> ConsumeCountAsync(
        IKafkaConsumer<string, string> consumer,
        int count,
        CancellationToken cancellationToken)
    {
        var records = new List<ConsumeResult<string, string>>(count);
        while (records.Count < count)
        {
            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(2), cancellationToken)
                .ConfigureAwait(false);
            if (record is not null)
            {
                records.Add(record.Value);
            }
        }

        return records;
    }

    private static async Task<ConsumeResult<string, string>> ConsumeMatchingAsync(
        IKafkaConsumer<string, string> consumer,
        Func<ConsumeResult<string, string>, bool> predicate,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(2), cancellationToken)
                .ConfigureAwait(false);
            if (record is not null && predicate(record.Value))
            {
                return record.Value;
            }
        }
    }

    private static async Task WaitForAssignmentAsync(
        IKafkaConsumer<string, string> consumer,
        Func<IReadOnlyCollection<TopicPartition>, bool> predicate,
        CancellationToken cancellationToken)
    {
        while (!predicate(consumer.Assignment))
        {
            _ = await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(500), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task WaitForPositionWithoutRecordsAsync(
        IKafkaConsumer<string, string> consumer,
        TopicPartition partition,
        long expectedPosition,
        CancellationToken cancellationToken)
    {
        while (consumer.GetPosition(partition) != expectedPosition)
        {
            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(500), cancellationToken)
                .ConfigureAwait(false);
            if (record is not null)
            {
                throw new InvalidOperationException(
                    $"Expected latest offset reset to skip {record.Value.TopicPartitionOffset}.");
            }
        }
    }

    private static async Task WaitForReassignedPositionWithoutRecordsAsync(
        KafkaConsumer<string, string> consumer,
        AssignmentCountingListener assignments,
        int assignmentsBeforeRecreation,
        TopicPartition partition,
        long expectedPosition,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            // OnPartitionsAssigned runs before the consumer applies that assignment, so the
            // assignment pass below applies the recreated partition and initializes its position.
            bool reassigned = assignments.Count > assignmentsBeforeRecreation;
            await consumer.EnsureAssignmentForPollAsync(cancellationToken).ConfigureAwait(false);
            if (reassigned && consumer.GetPosition(partition) == expectedPosition)
            {
                return;
            }

            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(500), cancellationToken)
                .ConfigureAwait(false);
            if (record is not null)
            {
                throw new InvalidOperationException(
                    $"Expected latest offset reset to skip {record.Value.TopicPartitionOffset}.");
            }
        }
    }

    private static async Task<Guid> RecreateTopicAsync(
        IAdminClient admin,
        string topic,
        Guid oldTopicId,
        int partitions,
        CancellationToken cancellationToken)
    {
        await admin.DeleteTopicsAsync([topic], cancellationToken: cancellationToken).ConfigureAwait(false);
        await CreateTopicAfterDeletionAsync(admin, topic, oldTopicId, partitions, cancellationToken)
            .ConfigureAwait(false);

        return await WaitForTopicIdAsync(
            admin,
            topic,
            topicId => topicId != Guid.Empty && topicId != oldTopicId,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateTopicAfterDeletionAsync(
        IAdminClient admin,
        string topic,
        Guid oldTopicId,
        int partitions,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await admin.CreateTopicsAsync([new NewTopic
                {
                    Name = topic,
                    NumPartitions = partitions,
                    ReplicationFactor = 1
                }], cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (KafkaException exception) when (exception.ErrorCode == ErrorCode.TopicAlreadyExists)
            {
                IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], cancellationToken)
                    .ConfigureAwait(false);
                if (descriptions.TryGetValue(topic, out TopicDescription? description) &&
                    description.ErrorCode == ErrorCode.None &&
                    description.TopicId != Guid.Empty &&
                    description.TopicId != oldTopicId &&
                    description.Partitions.Count == partitions)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<Guid> GetTopicIdAsync(
        IAdminClient admin,
        string topic,
        CancellationToken cancellationToken)
    {
        return await WaitForTopicIdAsync(
            admin,
            topic,
            static topicId => topicId != Guid.Empty,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Guid> WaitForTopicIdAsync(
        IAdminClient admin,
        string topic,
        Func<Guid, bool> predicate,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], cancellationToken)
                    .ConfigureAwait(false);
                if (descriptions.TryGetValue(topic, out TopicDescription? description) &&
                    description.ErrorCode == ErrorCode.None &&
                    predicate(description.TopicId))
                {
                    return description.TopicId;
                }
            }
            catch (KafkaException exception) when (exception.ErrorCode is ErrorCode.UnknownTopicOrPartition or ErrorCode.UnknownTopicId)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class AssignmentCountingListener(TopicPartition partition) : IRebalanceListener
    {
        private int _count;

        /// <summary>How many assignments included the partition.</summary>
        public int Count => Volatile.Read(ref _count);

        public ValueTask OnPartitionsAssignedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            foreach (TopicPartition assigned in partitions)
            {
                if (assigned == partition)
                {
                    Interlocked.Increment(ref _count);
                    break;
                }
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }
}
