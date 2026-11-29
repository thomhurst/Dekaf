using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Tests for <see cref="KafkaConsumer{TKey, TValue}.BuildFetchResult"/> to verify
/// that concurrent callers receive independent FetchRequestPartition instances
/// with correct snapshot offsets.
/// </summary>
public class BuildFetchResultTests
{
    private static readonly int[] s_expectedForgottenPartitions = [0, 2];
    private static readonly int[] s_expectedSingleForgottenPartition = [0];

    private static (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> Template, TopicPartition Tp)
        CreateSinglePartitionTemplate(string topic = "topic-a", int partition = 0)
    {
        var tp = new TopicPartition(topic, partition);
        var dict = new Dictionary<string, List<(FetchRequestPartition, TopicPartition)>>
        {
            [topic] =
            [
                (new FetchRequestPartition { Partition = partition, FetchOffset = 0, PartitionMaxBytes = 1_048_576 }, tp)
            ]
        };
        return (dict, tp);
    }

    private static ClusterMetadata CreateClusterMetadata(string topic, Guid topicId, int leaderEpoch = -1)
    {
        var clusterMetadata = new ClusterMetadata();
        clusterMetadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    Name = topic,
                    TopicId = topicId,
                    ErrorCode = ErrorCode.None,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 1,
                            LeaderEpoch = leaderEpoch,
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        }
                    ]
                }
            ]
        });

        return clusterMetadata;
    }

    [Test]
    public async Task BuildFetchResult_ReturnsFreshPartitionObjects_NotSharedReferences()
    {
        var tp0 = new TopicPartition("topic-a", 0);
        var tp1 = new TopicPartition("topic-a", 1);

        var fetchPositions = new ConcurrentDictionary<TopicPartition, long>();
        fetchPositions[tp0] = 100;
        fetchPositions[tp1] = 200;

        var templateDict = new Dictionary<string, List<(FetchRequestPartition, TopicPartition)>>
        {
            ["topic-a"] =
            [
                (new FetchRequestPartition { Partition = 0, FetchOffset = 0, PartitionMaxBytes = 1_048_576 }, tp0),
                (new FetchRequestPartition { Partition = 1, FetchOffset = 0, PartitionMaxBytes = 1_048_576 }, tp1)
            ]
        };

        List<FetchRequestTopic> result1 = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions);
        List<FetchRequestTopic> result2 = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions);

        // Different list instances
        await Assert.That(result1).IsNotSameReferenceAs(result2);

        // Different FetchRequestPartition instances
        IReadOnlyList<FetchRequestPartition> partitions1 = result1[0].Partitions;
        IReadOnlyList<FetchRequestPartition> partitions2 = result2[0].Partitions;
        await Assert.That(partitions1[0]).IsNotSameReferenceAs(partitions2[0]);
        await Assert.That(partitions1[1]).IsNotSameReferenceAs(partitions2[1]);

        // Both have correct offsets from _fetchPositions
        await Assert.That(partitions1[0].FetchOffset).IsEqualTo(100);
        await Assert.That(partitions1[1].FetchOffset).IsEqualTo(200);
        await Assert.That(partitions2[0].FetchOffset).IsEqualTo(100);
        await Assert.That(partitions2[1].FetchOffset).IsEqualTo(200);
    }

    [Test]
    public async Task BuildFetchResult_ConcurrentCallsWithChangingPositions_EachGetsOwnSnapshot()
    {
        var tp0 = new TopicPartition("topic-a", 0);
        var tp1 = new TopicPartition("topic-a", 1);

        var fetchPositions = new ConcurrentDictionary<TopicPartition, long>();
        fetchPositions[tp0] = 100;
        fetchPositions[tp1] = 200;

        var templateDict = new Dictionary<string, List<(FetchRequestPartition, TopicPartition)>>
        {
            ["topic-a"] =
            [
                (new FetchRequestPartition { Partition = 0, FetchOffset = 0, PartitionMaxBytes = 1_048_576 }, tp0),
                (new FetchRequestPartition { Partition = 1, FetchOffset = 0, PartitionMaxBytes = 1_048_576 }, tp1)
            ]
        };

        // Call 1 captures offsets [100, 200]
        List<FetchRequestTopic> result1 = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions);

        // Positions advance (simulating UpdateFetchPositionsFromPrefetch)
        fetchPositions[tp0] = 1100;
        fetchPositions[tp1] = 1200;

        // Call 2 captures offsets [1100, 1200]
        List<FetchRequestTopic> result2 = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions);

        // Call 1 still has original offsets (init-only, cannot be mutated)
        await Assert.That(result1[0].Partitions[0].FetchOffset).IsEqualTo(100);
        await Assert.That(result1[0].Partitions[1].FetchOffset).IsEqualTo(200);

        // Call 2 has updated offsets
        await Assert.That(result2[0].Partitions[0].FetchOffset).IsEqualTo(1100);
        await Assert.That(result2[0].Partitions[1].FetchOffset).IsEqualTo(1200);
    }

    [Test]
    public async Task BuildFetchResult_MissingPosition_SkipsPartitionAndTopic()
    {
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition _) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long>();

        List<FetchRequestTopic> result = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions);

        await Assert.That(result).IsEmpty();
    }

    [Test]
    public async Task BuildFetchResult_MixedPositions_SkipsOnlyMissingPartition()
    {
        var known = new TopicPartition("topic-a", 0);
        var missing = new TopicPartition("topic-a", 1);
        var templateDict = new Dictionary<string, List<(FetchRequestPartition, TopicPartition)>>
        {
            ["topic-a"] =
            [
                (new FetchRequestPartition { Partition = 0, FetchOffset = 0, PartitionMaxBytes = 1_048_576 }, known),
                (new FetchRequestPartition { Partition = 1, FetchOffset = 0, PartitionMaxBytes = 1_048_576 }, missing)
            ]
        };
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [known] = 42 };

        List<FetchRequestTopic> result = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions);

        await Assert.That(result).Count().IsEqualTo(1);
        await Assert.That(result[0].Partitions).Count().IsEqualTo(1);
        await Assert.That(result[0].Partitions[0].Partition).IsEqualTo(0);
        await Assert.That(result[0].Partitions[0].FetchOffset).IsEqualTo(42);
    }

    [Test]
    public async Task OffsetResolutionUnavailableError_IsRetriableAndContextual()
    {
        var partition = new TopicPartition("topic-a", 7);

        KafkaException error = KafkaConsumer<string, string>.CreateOffsetResolutionUnavailableException(partition);

        await Assert.That(error).IsTypeOf<KafkaException>();
        await Assert.That(error.IsRetriable).IsTrue();
        await Assert.That(error.Message).Contains("topic-a");
        await Assert.That(error.Message).Contains("7");
    }

    [Test]
    public async Task BuildFetchResult_WithClusterMetadata_PopulatesTopicId()
    {
        var topicId = Guid.NewGuid();
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = 42 };

        ClusterMetadata clusterMetadata = CreateClusterMetadata("topic-a", topicId);

        List<FetchRequestTopic> result = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions, clusterMetadata: clusterMetadata);

        await Assert.That(result[0].TopicId).IsEqualTo(topicId);
    }

    [Test]
    public async Task BuildFetchResult_WithLeaderEpochState_PopulatesFetchEpochs()
    {
        var topicId = Guid.NewGuid();
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = 42 };
        var lastConsumedLeaderEpochs = new ConcurrentDictionary<TopicPartition, int> { [tp0] = 8 };
        ClusterMetadata clusterMetadata = CreateClusterMetadata("topic-a", topicId, leaderEpoch: 6);

        List<FetchRequestTopic> result = KafkaConsumer<string, string>.BuildFetchResult(
            templateDict,
            fetchPositions,
            clusterMetadata: clusterMetadata,
            lastConsumedLeaderEpochs: lastConsumedLeaderEpochs);

        FetchRequestPartition partition = result[0].Partitions[0];
        await Assert.That(partition.CurrentLeaderEpoch).IsEqualTo(6);
        await Assert.That(partition.LastFetchedEpoch).IsEqualTo(8);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BuildFetchResult_PrefetchAheadOfConsumedPosition_SendsTheFetchedEpoch(bool rotated)
    {
        // The consumed position is still in epoch 8; the prefetch reached offset 42 in epoch 9.
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = 42 };
        var lastConsumedLeaderEpochs = new ConcurrentDictionary<TopicPartition, int> { [tp0] = 8 };
        var lastFetchedLeaderEpochs = new ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>
        {
            [tp0] = new(42, 9)
        };

        FetchRequestPartition partition = BuildSinglePartition(
            templateDict, fetchPositions, lastConsumedLeaderEpochs, lastFetchedLeaderEpochs, rotated);

        await Assert.That(partition.FetchOffset).IsEqualTo(42);
        await Assert.That(partition.LastFetchedEpoch).IsEqualTo(9);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BuildFetchResult_FetchedEpochOfAnotherOffset_ValidatesNothing(bool rotated)
    {
        // The recorded epoch belongs to offset 42 but the fetch position moved on (a concurrent
        // advance or reposition): neither it nor the older consumed epoch describes offset 50.
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = 50 };
        var lastConsumedLeaderEpochs = new ConcurrentDictionary<TopicPartition, int> { [tp0] = 8 };
        var lastFetchedLeaderEpochs = new ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>
        {
            [tp0] = new(42, 9)
        };

        FetchRequestPartition partition = BuildSinglePartition(
            templateDict, fetchPositions, lastConsumedLeaderEpochs, lastFetchedLeaderEpochs, rotated);

        await Assert.That(partition.LastFetchedEpoch).IsEqualTo(-1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BuildFetchResult_NoFetchedEpochRecorded_SendsTheConsumedEpoch(bool rotated)
    {
        // After a seek or reset the fetch position is the consumed position.
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = 42 };
        var lastConsumedLeaderEpochs = new ConcurrentDictionary<TopicPartition, int> { [tp0] = 8 };
        var lastFetchedLeaderEpochs = new ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>();

        FetchRequestPartition partition = BuildSinglePartition(
            templateDict, fetchPositions, lastConsumedLeaderEpochs, lastFetchedLeaderEpochs, rotated);

        await Assert.That(partition.LastFetchedEpoch).IsEqualTo(8);
    }

    [Test]
    public async Task BuildFetchResult_UnknownFetchedEpochAndLargeOffset_RoundTrips()
    {
        // An unknown epoch (-1) is sent as recorded instead of falling back to the consumed one,
        // and an offset beyond 32 bits still finds its own epoch.
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        long offset = (5L << 32) + 7;
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = offset };
        var lastConsumedLeaderEpochs = new ConcurrentDictionary<TopicPartition, int> { [tp0] = 3 };
        var lastFetchedLeaderEpochs = new ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>
        {
            [tp0] = new(offset, -1)
        };

        FetchRequestPartition unknown = BuildSinglePartition(
            templateDict, fetchPositions, lastConsumedLeaderEpochs, lastFetchedLeaderEpochs, rotated: false);
        await Assert.That(unknown.LastFetchedEpoch).IsEqualTo(-1);

        lastFetchedLeaderEpochs[tp0].Record(offset, int.MaxValue);
        FetchRequestPartition largest = BuildSinglePartition(
            templateDict, fetchPositions, lastConsumedLeaderEpochs, lastFetchedLeaderEpochs, rotated: false);
        await Assert.That(largest.LastFetchedEpoch).IsEqualTo(int.MaxValue);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BuildFetchResult_FetchedEpochOfOffsetThatDiffersAbove32Bits_ValidatesNothing(bool rotated)
    {
        // Offsets 2^32 apart share their low half. An epoch recorded for one must not be sent
        // for the other: the broker would report a divergence that never happened.
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = (1L << 32) + 42 };
        var lastConsumedLeaderEpochs = new ConcurrentDictionary<TopicPartition, int> { [tp0] = 8 };
        var lastFetchedLeaderEpochs = new ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>
        {
            [tp0] = new(42, 9)
        };

        FetchRequestPartition partition = BuildSinglePartition(
            templateDict, fetchPositions, lastConsumedLeaderEpochs, lastFetchedLeaderEpochs, rotated);

        await Assert.That(partition.LastFetchedEpoch).IsEqualTo(-1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BuildFetchResult_FetchedEpochCleared_SendsTheConsumedEpoch(bool rotated)
    {
        // A seek or reset clears the record in place; the consumed epoch applies again.
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = 42 };
        var lastConsumedLeaderEpochs = new ConcurrentDictionary<TopicPartition, int> { [tp0] = 8 };
        var fetched = new FetchedLeaderEpoch(42, 9);
        fetched.Clear();
        var lastFetchedLeaderEpochs = new ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch> { [tp0] = fetched };

        FetchRequestPartition partition = BuildSinglePartition(
            templateDict, fetchPositions, lastConsumedLeaderEpochs, lastFetchedLeaderEpochs, rotated);

        await Assert.That(partition.LastFetchedEpoch).IsEqualTo(8);
    }

    private static FetchRequestPartition BuildSinglePartition(
        Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict,
        ConcurrentDictionary<TopicPartition, long> fetchPositions,
        ConcurrentDictionary<TopicPartition, int> lastConsumedLeaderEpochs,
        ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch> lastFetchedLeaderEpochs,
        bool rotated)
    {
        List<FetchRequestTopic> result = rotated
            ? KafkaConsumer<string, string>.BuildRotatedFetchResult(
                templateDict,
                fetchPositions,
                ["topic-a"],
                topicRotation: 0,
                partitionRotation: 0,
                lastConsumedLeaderEpochs: lastConsumedLeaderEpochs,
                lastFetchedLeaderEpochs: lastFetchedLeaderEpochs)
            : KafkaConsumer<string, string>.BuildFetchResult(
                templateDict,
                fetchPositions,
                lastConsumedLeaderEpochs: lastConsumedLeaderEpochs,
                lastFetchedLeaderEpochs: lastFetchedLeaderEpochs);
        return result[0].Partitions[0];
    }

    [Test]
    public async Task BuildFetchResult_WithClusterMetadata_TopicNotInMetadata_ReturnsEmptyGuid()
    {
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate("unknown-topic");
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = 0 };

        List<FetchRequestTopic> result = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions, clusterMetadata: new ClusterMetadata());

        await Assert.That(result[0].TopicId).IsEqualTo(Guid.Empty);
    }

    [Test]
    public async Task BuildFetchResult_NullClusterMetadata_ReturnsEmptyGuid()
    {
        (Dictionary<string, List<(FetchRequestPartition, TopicPartition)>> templateDict, TopicPartition tp0) = CreateSinglePartitionTemplate();
        var fetchPositions = new ConcurrentDictionary<TopicPartition, long> { [tp0] = 0 };

        List<FetchRequestTopic> result = KafkaConsumer<string, string>.BuildFetchResult(templateDict, fetchPositions, clusterMetadata: null);

        await Assert.That(result[0].TopicId).IsEqualTo(Guid.Empty);
    }

    [Test]
    public async Task BuildForgottenTopicsData_WithClusterMetadata_PopulatesTopicId()
    {
        var topicId = Guid.NewGuid();
        var forgottenPartitions = new Dictionary<string, List<int>>
        {
            ["topic-a"] = [0, 2]
        };
        ClusterMetadata clusterMetadata = CreateClusterMetadata("topic-a", topicId);

        List<ForgottenTopic> result = KafkaConsumer<string, string>.BuildForgottenTopicsData(forgottenPartitions, clusterMetadata);

        await Assert.That(result[0].Topic).IsEqualTo("topic-a");
        await Assert.That(result[0].TopicId).IsEqualTo(topicId);
        await Assert.That(result[0].Partitions).IsEquivalentTo(s_expectedForgottenPartitions);
    }

    [Test]
    public async Task BuildForgottenTopicsData_WithMissingMetadata_ReturnsEmptyGuid()
    {
        var forgottenPartitions = new Dictionary<string, List<int>>
        {
            ["unknown-topic"] = [1]
        };

        List<ForgottenTopic> result = KafkaConsumer<string, string>.BuildForgottenTopicsData(forgottenPartitions, new ClusterMetadata());

        await Assert.That(result[0].TopicId).IsEqualTo(Guid.Empty);
    }

    [Test]
    public async Task BuildForgottenTopicsData_CopiesPartitions()
    {
        var partitions = new List<int> { 0 };
        var forgottenPartitions = new Dictionary<string, List<int>>
        {
            ["topic-a"] = partitions
        };

        List<ForgottenTopic> result = KafkaConsumer<string, string>.BuildForgottenTopicsData(forgottenPartitions);
        partitions.Add(1);

        await Assert.That(result[0].Partitions).IsEquivalentTo(s_expectedSingleForgottenPartition);
    }
}
