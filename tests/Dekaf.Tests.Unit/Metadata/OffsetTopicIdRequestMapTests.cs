using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Metadata;

public sealed class OffsetTopicIdRequestMapTests
{
    [Test]
    public async Task AddTopic_MissingId_ThrowsRetriableUnknownTopicId()
    {
        ClusterMetadata metadata = CreateMetadata(Guid.Empty);
        var map = new OffsetTopicIdRequestMap(metadata, 1);

        KafkaException? exception = await Assert.That(() => map.AddTopic("test-topic", "OffsetFetch"))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(exception.IsRetriable).IsTrue();
        await Assert.That(ErrorCode.UnknownTopicId.RequiresMetadataRefresh()).IsTrue();
    }

    [Test]
    public async Task MatchResponseTopic_UnknownOrDuplicateId_ThrowsUnknownTopicId()
    {
        var topicId = Guid.NewGuid();
        ClusterMetadata metadata = CreateMetadata(topicId);
        var map = new OffsetTopicIdRequestMap(metadata, 1);
        map.AddTopic("test-topic", "OffsetCommit");
        ClusterMetadataSnapshot responseSnapshot = map.CaptureResponseSnapshot();

        KafkaException? unknown = await Assert.That(() =>
                map.MatchResponseTopic(
                    Guid.NewGuid(),
                    responseSnapshot,
                    "OffsetCommit",
                    responseMismatchIsRetriable: false))
            .Throws<KafkaException>();
        await Assert.That(unknown!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(unknown.IsRetriable).IsFalse();

        await Assert.That(map.MatchResponseTopic(
                topicId,
                responseSnapshot,
                "OffsetCommit",
                responseMismatchIsRetriable: false))
            .IsEqualTo("test-topic");

        KafkaException? duplicate = await Assert.That(() =>
                map.MatchResponseTopic(
                    topicId,
                    responseSnapshot,
                    "OffsetCommit",
                    responseMismatchIsRetriable: false))
            .Throws<KafkaException>();
        await Assert.That(duplicate!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(duplicate.IsRetriable).IsFalse();
    }

    [Test]
    public async Task MatchResponseTopic_TopicRecreatedInFlight_RejectsStaleId()
    {
        var oldTopicId = Guid.NewGuid();
        ClusterMetadata metadata = CreateMetadata(oldTopicId);
        metadata.RetainOffsetTopics(["test-topic"]);
        var map = new OffsetTopicIdRequestMap(metadata, 1);
        map.AddTopic("test-topic", "OffsetFetch");

        metadata.Update(CreateMetadataResponse(Guid.NewGuid()), mergeTopics: true);
        metadata.Update(new MetadataResponse { Brokers = [], Topics = [] }, mergeTopics: false, scope: []);

        KafkaException? exception = await Assert.That(() =>
                map.MatchResponseTopic(
                    oldTopicId,
                    map.CaptureResponseSnapshot(),
                    "OffsetFetch",
                    responseMismatchIsRetriable: true))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(exception.IsRetriable).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MatchResponseTopic_AuthoritativeRefreshOmitsTopic_RejectsStaleId(bool allTopics)
    {
        var topicId = Guid.NewGuid();
        ClusterMetadata metadata = CreateMetadata(topicId);
        metadata.RetainOffsetTopics(["test-topic"]);
        var map = new OffsetTopicIdRequestMap(metadata, 1);
        map.AddTopic("test-topic", "OffsetCommit");

        metadata.Update(new MetadataResponse { Brokers = [], Topics = [] }, mergeTopics: false,
            scope: allTopics ? null : [new MetadataRequestTopic { Name = "test-topic" }]);

        KafkaException? exception = await Assert.That(() => map.MatchResponseTopic(
                topicId, map.CaptureResponseSnapshot(), "OffsetCommit", responseMismatchIsRetriable: false))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(exception.IsRetriable).IsFalse();
    }

    private static ClusterMetadata CreateMetadata(Guid topicId)
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse(topicId));
        return metadata;
    }

    private static MetadataResponse CreateMetadataResponse(Guid topicId)
    {
        return new()
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    Name = "test-topic",
                    TopicId = topicId,
                    ErrorCode = ErrorCode.None,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            PartitionIndex = 0,
                            LeaderId = 1,
                            ErrorCode = ErrorCode.None,
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        }
                    ]
                }
            ]
        };
    }
}
