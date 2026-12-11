using System.Buffers;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class FetchSessionHandlerTests
{
    [Test]
    public async Task Build_FirstRequest_UsesInitialEpochAndFullPartitionSet()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics = Topics(("topic-a", 0, 100, 1024));

        FetchSessionBuildResult build = handler.Build(topics, clusterMetadata: null);

        await Assert.That(build.SessionId).IsEqualTo(0);
        await Assert.That(build.SessionEpoch).IsEqualTo(0);
        await Assert.That(build.IsFull).IsTrue();
        await Assert.That(build.Topics[0].Partitions).Count().IsEqualTo(1);
        await Assert.That(build.ForgottenTopicsData).IsNull();
    }

    [Test]
    public async Task Build_AfterSuccessfulInitialResponse_SendsOnlyChangedPartitions()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> initial = Topics(("topic-a", 0, 100, 1024), ("topic-a", 1, 200, 1024));

        handler.Build(initial, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult unchanged = handler.Build(initial, clusterMetadata: null);
        await Assert.That(unchanged.SessionId).IsEqualTo(42);
        await Assert.That(unchanged.SessionEpoch).IsEqualTo(1);
        await Assert.That(unchanged.IsFull).IsFalse();
        await Assert.That(unchanged.Topics).IsEmpty();

        FetchSessionBuildResult changed = handler.Build(Topics(("topic-a", 0, 101, 1024), ("topic-a", 1, 200, 1024)), clusterMetadata: null);
        await Assert.That(changed.Topics).Count().IsEqualTo(1);
        await Assert.That(changed.Topics[0].Partitions).Count().IsEqualTo(1);
        await Assert.That(changed.Topics[0].Partitions[0].Partition).IsEqualTo(0);
        await Assert.That(changed.Topics[0].Partitions[0].FetchOffset).IsEqualTo(101);
    }

    [Test]
    public async Task Build_IncrementalEveryPartitionOfATopicChanged_ReusesTheDesiredTopic()
    {
        var handler = new FetchSessionHandler();
        handler.Build(Topics(("topic-a", 0, 100, 1024), ("topic-a", 1, 200, 1024)), clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));

        List<FetchRequestTopic> advanced = Topics(("topic-a", 0, 101, 1024), ("topic-a", 1, 201, 1024));
        FetchSessionBuildResult build = handler.Build(advanced, clusterMetadata: null);

        await Assert.That(build.IsFull).IsFalse();
        await Assert.That(build.Topics).Count().IsEqualTo(1);
        await Assert.That(build.Topics[0]).IsSameReferenceAs(advanced[0]);
    }

    [Test]
    public async Task Build_RepeatedIncrementalBuilds_ReturnOnlyEachBuildsChanges()
    {
        var handler = new FetchSessionHandler();
        handler.Build(
            Topics(("topic-a", 0, 100, 1024), ("topic-a", 1, 200, 1024), ("topic-b", 0, 300, 1024)),
            clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult first = handler.Build(
            Topics(("topic-a", 0, 101, 1024), ("topic-a", 1, 200, 1024), ("topic-b", 0, 301, 1024)),
            clusterMetadata: null);
        string firstChanges = Describe(first.Topics);
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult second = handler.Build(
            Topics(("topic-a", 0, 101, 1024), ("topic-a", 1, 202, 1024), ("topic-b", 0, 301, 1024)),
            clusterMetadata: null);
        string secondChanges = Describe(second.Topics);

        await Assert.That(firstChanges).IsEqualTo("topic-a:0@101,topic-b:0@301");
        await Assert.That(secondChanges).IsEqualTo("topic-a:1@202");
    }

    [Test]
    public async Task HandleResponse_RepeatedForOneBuild_KeepsTheAcceptedPartitions()
    {
        var handler = new FetchSessionHandler();
        handler.Build(Topics(("topic-a", 0, 100, 1024)), clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));
        List<FetchRequestTopic> advanced = Topics(("topic-a", 0, 150, 1024));
        handler.Build(advanced, clusterMetadata: null);

        handler.HandleResponse(Response(sessionId: 42));
        handler.HandleResponse(Response(sessionId: 42));
        FetchSessionBuildResult next = handler.Build(advanced, clusterMetadata: null);

        await Assert.That(next.IsFull).IsFalse();
        await Assert.That(next.Topics).IsEmpty();
        await Assert.That(next.ForgottenTopicsData).IsNull();
    }

    [Test]
    public async Task BuildAndHandleResponse_SteadyStateIncremental_DoNotAllocate()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> initial = Topics(
            ("topic-a", 0, 100, 1024),
            ("topic-a", 1, 200, 1024),
            ("topic-b", 0, 300, 1024));
        List<FetchRequestTopic> partlyChanged = Topics(
            ("topic-a", 0, 101, 1024),
            ("topic-a", 1, 200, 1024),
            ("topic-b", 0, 301, 1024));
        FetchResponse accepted = Response(sessionId: 42);
        handler.Build(initial, clusterMetadata: null);
        handler.HandleResponse(accepted);

        // Warm the scratch lists and dictionaries, then measure one more alternating round.
        for (int i = 0; i < 4; i++)
        {
            handler.Build(partlyChanged, clusterMetadata: null);
            handler.HandleResponse(accepted);
            handler.Build(initial, clusterMetadata: null);
            handler.HandleResponse(accepted);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        FetchSessionBuildResult build = handler.Build(partlyChanged, clusterMetadata: null);
        int changedTopics = build.Topics.Count;
        handler.HandleResponse(accepted);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(changedTopics).IsEqualTo(2);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task HandleResponse_IncrementalAccepted_NextRequestOmitsTheUpdatedPartition()
    {
        // Once the broker accepts an incremental request, its session holds the new position, so
        // the next incremental request must not resend it. This needs the cached partitions to
        // follow incremental replies, not only the full one that opened the session.
        var handler = new FetchSessionHandler();
        handler.Build(Topics(("topic-a", 0, 100, 1024), ("topic-a", 1, 200, 1024)), clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));

        List<FetchRequestTopic> advanced = Topics(("topic-a", 0, 150, 1024), ("topic-a", 1, 200, 1024));
        FetchSessionBuildResult update = handler.Build(advanced, clusterMetadata: null);
        await Assert.That(update.IsFull).IsFalse();
        await Assert.That(update.Topics).Count().IsEqualTo(1);
        await Assert.That(handler.HandleResponse(Response(sessionId: 42))).IsTrue();

        FetchSessionBuildResult next = handler.Build(advanced, clusterMetadata: null);

        await Assert.That(next.SessionId).IsEqualTo(42);
        await Assert.That(next.SessionEpoch).IsEqualTo(2);
        await Assert.That(next.IsFull).IsFalse();
        await Assert.That(next.Topics).IsEmpty();
    }

    [Test]
    public async Task IncrementalSession_ContinuesAcrossV16AndV18Requests()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics = Topics(("topic-a", 0, 100, 1024));

        handler.Build(topics, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult version18 = handler.Build(topics, clusterMetadata: null);
        byte[] version18Bytes = Serialize(version18, version: 18);
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult version16 = handler.Build(topics, clusterMetadata: null);
        byte[] version16Bytes = Serialize(version16, version: 16);

        await Assert.That(version18.SessionId).IsEqualTo(42);
        await Assert.That(version18.SessionEpoch).IsEqualTo(1);
        await Assert.That(version16.SessionId).IsEqualTo(42);
        await Assert.That(version16.SessionEpoch).IsEqualTo(2);
        await Assert.That(version18Bytes.Length).IsEqualTo(version16Bytes.Length);
    }

    [Test]
    public async Task Build_LastFetchedEpochChanged_SendsPartitionUpdate()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> initial = TopicsWithEpoch(lastFetchedEpoch: 7);

        handler.Build(initial, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult changed = handler.Build(TopicsWithEpoch(lastFetchedEpoch: -1), clusterMetadata: null);

        await Assert.That(changed.Topics).Count().IsEqualTo(1);
        await Assert.That(changed.Topics[0].Partitions).Count().IsEqualTo(1);
        await Assert.That(changed.Topics[0].Partitions[0].LastFetchedEpoch).IsEqualTo(-1);
    }

    [Test]
    public async Task Build_IncrementalDetectsForgottenPartitions()
    {
        var topicId = Guid.NewGuid();
        ClusterMetadata metadata = Metadata("topic-a", topicId);
        var handler = new FetchSessionHandler();

        handler.Build(Topics(("topic-a", 0, 100, 1024), ("topic-a", 1, 200, 1024)), metadata);
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult build = handler.Build(Topics(("topic-a", 1, 200, 1024)), metadata);

        await Assert.That(build.ForgottenTopicsData).IsNotNull();
        await Assert.That(build.ForgottenTopicsData![0].Topic).IsEqualTo("topic-a");
        await Assert.That(build.ForgottenTopicsData[0].TopicId).IsEqualTo(topicId);
        await Assert.That(build.ForgottenTopicsData[0].Partitions).IsEquivalentTo([0]);
    }

    [Test]
    public async Task Build_NoDesiredPartitions_ClosesActiveSession()
    {
        var handler = new FetchSessionHandler();

        handler.Build(Topics(("topic-a", 0, 100, 1024)), clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult build = handler.Build([], clusterMetadata: null);

        await Assert.That(build.SessionId).IsEqualTo(42);
        await Assert.That(build.SessionEpoch).IsEqualTo(-1);
        await Assert.That(build.Topics).IsEmpty();
        await Assert.That(handler.HasActiveSession).IsFalse();
    }

    [Test]
    public async Task HandleResponse_FetchSessionIdNotFound_ResetsToInitial()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics = Topics(("topic-a", 0, 100, 1024));

        handler.Build(topics, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));
        handler.HandleResponse(Response(sessionId: 0, ErrorCode.FetchSessionIdNotFound));

        FetchSessionBuildResult build = handler.Build(topics, clusterMetadata: null);

        await Assert.That(build.SessionId).IsEqualTo(0);
        await Assert.That(build.SessionEpoch).IsEqualTo(0);
        await Assert.That(build.IsFull).IsTrue();
    }

    [Test]
    public async Task HandleResponse_SessionRejections_CountUntilAFetchSucceeds()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics = Topics(("topic-a", 0, 100, 1024));

        handler.Build(topics, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));
        handler.HandleResponse(Response(sessionId: 0, ErrorCode.FetchSessionIdNotFound));
        handler.Build(topics, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 0, ErrorCode.InvalidFetchSessionEpoch));
        int beforeSuccess = handler.ConsecutiveSessionResets;

        handler.Build(topics, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 43));
        int afterSuccess = handler.ConsecutiveSessionResets;

        handler.HandleResponse(Response(sessionId: 0, ErrorCode.FetchSessionTopicIdError));

        await Assert.That(beforeSuccess).IsEqualTo(2);
        await Assert.That(afterSuccess).IsEqualTo(0);
        await Assert.That(handler.ConsecutiveSessionResets).IsEqualTo(0);
    }

    [Test]
    public async Task HandleResponse_InvalidEpoch_ClosesExistingAndAttemptsNewSession()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics = Topics(("topic-a", 0, 100, 1024));

        handler.Build(topics, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));
        handler.HandleResponse(Response(sessionId: 42, ErrorCode.InvalidFetchSessionEpoch));

        FetchSessionBuildResult build = handler.Build(topics, clusterMetadata: null);

        await Assert.That(build.SessionId).IsEqualTo(42);
        await Assert.That(build.SessionEpoch).IsEqualTo(0);
        await Assert.That(build.IsFull).IsTrue();
    }

    [Test]
    public async Task HandleResponse_FullReplyWithoutSession_AfterInvalidEpoch_DropsTheStaleSessionId()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics = Topics(("topic-a", 0, 100, 1024));

        handler.Build(topics, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));
        handler.HandleResponse(Response(sessionId: 42, ErrorCode.InvalidFetchSessionEpoch));

        // The full request that closes session 42 is answered without a new session,
        // for example because the broker's session cache is full.
        FetchSessionBuildResult retry = handler.Build(topics, clusterMetadata: null);
        await Assert.That(retry.IsFull).IsTrue();
        handler.HandleResponse(Response(sessionId: 0));

        FetchSessionBuildResult next = handler.Build(topics, clusterMetadata: null);

        await Assert.That(handler.HasActiveSession).IsFalse();
        await Assert.That(next.SessionId).IsEqualTo(0);
        await Assert.That(next.SessionEpoch).IsEqualTo(0);
        await Assert.That(next.IsFull).IsTrue();
    }

    [Test]
    public async Task HandleResponse_IncrementalReplyWithoutSession_StartsANewSession()
    {
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics = Topics(("topic-a", 0, 100, 1024));

        handler.Build(topics, clusterMetadata: null);
        handler.HandleResponse(Response(sessionId: 42));
        FetchSessionBuildResult incremental = handler.Build(topics, clusterMetadata: null);
        await Assert.That(incremental.IsFull).IsFalse();

        // A successful reply without a session id means the broker closed the session.
        handler.HandleResponse(Response(sessionId: 0));

        FetchSessionBuildResult next = handler.Build(topics, clusterMetadata: null);

        await Assert.That(handler.HasActiveSession).IsFalse();
        await Assert.That(next.SessionId).IsEqualTo(0);
        await Assert.That(next.SessionEpoch).IsEqualTo(0);
        await Assert.That(next.IsFull).IsTrue();
        await Assert.That(next.Topics.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ResponseTopicName_UsesMetadataFromActiveSession()
    {
        var oldTopicId = Guid.NewGuid();
        var newTopicId = Guid.NewGuid();
        ClusterMetadata metadata = Metadata("topic-a", oldTopicId);
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics = Topics(("topic-a", 0, 100, 1024));

        handler.BuildFromSnapshot(topics, metadata.CaptureSnapshot());
        handler.HandleResponse(Response(sessionId: 42));

        metadata.Update(CreateMetadataResponse("topic-a", newTopicId));
        handler.BuildFromSnapshot(topics, metadata.CaptureSnapshot());
        handler.HandleResponse(Response(sessionId: 42));

        bool resolved = handler.TryResolveResponseTopicName(oldTopicId, out string topic);

        await Assert.That(resolved).IsTrue();
        await Assert.That(topic).IsEqualTo("topic-a");
    }

    [Test]
    public async Task Build_TopicIdentifiedOnlyById_KeysSessionByMetadataName()
    {
        var topicId = Guid.NewGuid();
        ClusterMetadata metadata = Metadata("topic-a", topicId);
        var handler = new FetchSessionHandler();
        List<FetchRequestTopic> topics =
        [
            new FetchRequestTopic
            {
                TopicId = topicId,
                Partitions = [new FetchRequestPartition { Partition = 0, FetchOffset = 100, PartitionMaxBytes = 1024 }]
            }
        ];

        handler.BuildFromSnapshot(topics, metadata.CaptureSnapshot());
        handler.HandleResponse(Response(sessionId: 42));

        FetchSessionBuildResult unchanged = handler.BuildFromSnapshot(topics, metadata.CaptureSnapshot());

        await Assert.That(unchanged.IsFull).IsFalse();
        await Assert.That(unchanged.Topics).IsEmpty();
        await Assert.That(unchanged.ForgottenTopicsData).IsNull();
    }

    private static string Describe(IReadOnlyList<FetchRequestTopic> topics)
    {
        return string.Join(',', topics.SelectMany(static topic => topic.Partitions.Select(
            partition => $"{topic.Topic}:{partition.Partition}@{partition.FetchOffset}")));
    }

    private static FetchResponse Response(int sessionId, ErrorCode errorCode = ErrorCode.None)
    {
        return new()
        {
            SessionId = sessionId,
            ErrorCode = errorCode,
            Responses = []
        };
    }

    private static byte[] Serialize(FetchSessionBuildResult build, short version)
    {
        var request = new FetchRequest
        {
            MaxWaitMs = 500,
            MinBytes = 1,
            SessionId = build.SessionId,
            SessionEpoch = build.SessionEpoch,
            Topics = build.Topics,
            ForgottenTopicsData = build.ForgottenTopicsData
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        request.Write(ref writer, version);
        return buffer.WrittenSpan.ToArray();
    }

    private static List<FetchRequestTopic> Topics(params (string Topic, int Partition, long Offset, int MaxBytes)[] partitions)
    {
        var grouped = new Dictionary<string, List<FetchRequestPartition>>();
        foreach ((string topic, int partition, long offset, int maxBytes) in partitions)
        {
            if (!grouped.TryGetValue(topic, out List<FetchRequestPartition>? list))
            {
                list = [];
                grouped[topic] = list;
            }

            list.Add(new FetchRequestPartition
            {
                Partition = partition,
                FetchOffset = offset,
                PartitionMaxBytes = maxBytes
            });
        }

        var result = new List<FetchRequestTopic>(grouped.Count);
        foreach ((string topic, List<FetchRequestPartition> topicPartitions) in grouped)
        {
            result.Add(new FetchRequestTopic
            {
                Topic = topic,
                Partitions = topicPartitions
            });
        }

        return result;
    }

    private static List<FetchRequestTopic> TopicsWithEpoch(int lastFetchedEpoch)
    {
        return [
        new FetchRequestTopic
        {
            Topic = "topic-a",
            Partitions =
            [
                new FetchRequestPartition
                {
                    Partition = 0,
                    FetchOffset = 100,
                    PartitionMaxBytes = 1024,
                    CurrentLeaderEpoch = 8,
                    LastFetchedEpoch = lastFetchedEpoch
                }
            ]
        }
    ];
    }

    private static ClusterMetadata Metadata(string topic, Guid topicId)
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse(topic, topicId));
        return metadata;
    }

    private static MetadataResponse CreateMetadataResponse(string topic, Guid topicId)
    {
        return new()
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    Name = topic,
                    TopicId = topicId,
                    ErrorCode = ErrorCode.None,
                    Partitions = [new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] }]
                }
            ]
        };
    }
}
