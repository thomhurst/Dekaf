using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// A subscribed consumer that subscribes again still owns its partitions until the group revokes them.
/// </summary>
public sealed partial class ConsumerDirtyCommitTests
{
    private static readonly TopicPartition s_topicB0 = new("topic-b", 0);

    [Test]
    [Arguments("Topics")]
    [Arguments("Filter")]
    [Arguments("Pattern")]
    public async Task SubscribeAgain_TopicStaysSubscribed_KeepsPositionAndStoredOffset(string subscription)
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer([], ErrorCode.None);
        consumer.Subscribe("topic-a");
        PublishInitializedAssignment(consumer, s_ownedP0);
        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 7));

        switch (subscription)
        {
            case "Topics":
                consumer.Subscribe("topic-a", "topic-b");
                break;
            case "Filter":
                consumer.Subscribe(static topic => topic.StartsWith("topic", StringComparison.Ordinal));
                break;
            default:
                consumer.SubscribePattern("topic-.*");
                break;
        }

        await Assert.That(consumer.Assignment.ToArray()).IsEquivalentTo(new[] { s_ownedP0 });
        await Assert.That(consumer.GetPosition(s_ownedP0)).IsEqualTo(7);
        await Assert.That(GetDirtyStoredOffsets(consumer)[s_ownedP0]).IsEqualTo(7);
        await Assert.That(GetWithheldPartitions(consumer)).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SubscribeAgain_TopicRemoved_WithholdsItsPartitionsAndKeepsTheirStoredOffset(bool filter)
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None, OffsetCommitMode.Auto);
        consumer.Subscribe("topic-a", "topic-b");
        PublishInitializedAssignment(consumer, s_ownedP0, s_topicB0);
        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 7));

        if (filter)
        {
            consumer.Subscribe(static topic => topic == "topic-b");
        }
        else
        {
            consumer.Subscribe("topic-b");
        }

        await Assert.That(GetWithheldPartitions(consumer)).IsEquivalentTo(new[] { s_ownedP0 });
        // Only the application's own pauses are visible.
        await Assert.That(consumer.Paused).IsEmpty();

        await CommitRevokedOffsetsAsync(consumer, [s_ownedP0]);
        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 7)
        ]);
    }

    [Test]
    [Arguments("Subscribe")]
    [Arguments("Assign")]
    [Arguments("IncrementalAssign")]
    public async Task RemovedTopic_WantedAgainBeforeItsRevocation_ContinuesAtItsPosition(string call)
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer([], ErrorCode.None);
        consumer.Subscribe("topic-a");
        PublishInitializedAssignment(consumer, s_ownedP0);
        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 7));
        consumer.Subscribe("topic-b");
        await Assert.That(GetWithheldPartitions(consumer)).IsEquivalentTo(new[] { s_ownedP0 });

        switch (call)
        {
            case "Subscribe":
                consumer.Subscribe("topic-a");
                break;
            case "Assign":
                consumer.Assign(s_ownedP0);
                break;
            default:
                consumer.IncrementalAssign([new TopicPartitionOffset("topic-a", 0, -1)]);
                break;
        }

        await Assert.That(GetWithheldPartitions(consumer)).IsEmpty();
        await Assert.That(consumer.GetPosition(s_ownedP0)).IsEqualTo(7);
    }

    [Test]
    public async Task SubscribeAgain_WithoutTopics_ClearsTheAssignment()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer([], ErrorCode.None);
        consumer.Subscribe("topic-a");
        PublishInitializedAssignment(consumer, s_ownedP0);
        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 7));

        consumer.Subscribe();

        await Assert.That(consumer.Assignment).IsEmpty();
        await Assert.That(consumer.GetPosition(s_ownedP0)).IsNull();
        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
    }

    [Test]
    public async Task Subscribe_AfterManualAssignment_DropsTheManualPartitions()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer([], ErrorCode.None);
        consumer.IncrementalAssign([new TopicPartitionOffset("topic-a", 0, 7)]);

        consumer.Subscribe("topic-a");

        await Assert.That(consumer.Assignment).IsEmpty();
        await Assert.That(consumer.GetPosition(s_ownedP0)).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManualAssignment_KeepsARevokedPartition_FetchesAgainFromTheConsumedPosition(bool incremental)
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer([], ErrorCode.None);
        consumer.Subscribe("topic-a");
        PublishInitializedAssignment(consumer, s_ownedP0);
        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 7));
        // Prefetch is ahead of the application. The revocation discards what it fetched.
        ConcurrentDictionary<TopicPartition, long> fetchPositions = GetFetchPositions(consumer);
        fetchPositions[s_ownedP0] = 20;
        RevokeInCoordinator(GetCoordinator(consumer), [s_ownedP0]);

        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset("topic-a", 0, -1)]);
        }
        else
        {
            consumer.Assign(s_ownedP0);
        }

        await Assert.That(fetchPositions[s_ownedP0]).IsEqualTo(7);
        await Assert.That(consumer.GetPosition(s_ownedP0)).IsEqualTo(7);
    }

    [Test]
    public async Task IncrementalAssign_ExplicitOffsetForPartitionLostWithUnreadRecords_StartsAtThatOffset()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer([], ErrorCode.None);
        consumer.Subscribe("topic-a");
        PublishInitializedAssignment(consumer, s_ownedP0);
        long ownershipStart = ((ConcurrentDictionary<TopicPartition, long>)typeof(KafkaConsumer<string, string>)
                .GetField("_ownershipStartGenerations", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(consumer)!)[s_ownedP0];
        // The lost membership returned offset 0 from a fetch that still holds offset 1. Assignment
        // sync dropped the partition before the consume loop discarded that fetch.
        var fetch = PendingFetchData.Create("topic-a", 0, Array.Empty<RecordBatch>(), ownershipStart: ownershipStart);
        fetch.TrackConsumed(0, messageBytes: 0);
        EnqueuePendingFetch(consumer, fetch);
        RevokeInCoordinator(GetCoordinator(consumer), [s_ownedP0]);
        RevokeLikeAssignmentSync(consumer, s_ownedP0);

        consumer.IncrementalAssign([new TopicPartitionOffset("topic-a", 0, 0)]);

        await Assert.That(consumer.GetPosition(s_ownedP0)).IsEqualTo(0);
        await Assert.That(GetFetchPositions(consumer)[s_ownedP0]).IsEqualTo(0);
        var queued = (IEnumerable<PendingFetchData>)typeof(KafkaConsumer<string, string>)
            .GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
        await Assert.That(queued).IsEmpty();
    }

    private static ConcurrentDictionary<TopicPartition, long> GetFetchPositions(KafkaConsumer<string, string> consumer)
    {
        return (ConcurrentDictionary<TopicPartition, long>)typeof(KafkaConsumer<string, string>)
            .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
    }

    private static TopicPartition[] GetWithheldPartitions(KafkaConsumer<string, string> consumer)
    {
        return [.. (IEnumerable<TopicPartition>)typeof(KafkaConsumer<string, string>)
            .GetField("_pausedSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!];
    }
}
