using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Metadata;

/// <summary>
/// Request-local topic name/ID mapping for offset APIs that replace topic names with IDs.
/// </summary>
internal sealed class OffsetTopicIdRequestMap : IDisposable
{
    private readonly ClusterMetadata _metadata;
    private readonly ClusterMetadataSnapshot _requestSnapshot;
    private readonly Dictionary<Guid, string> _unmatchedTopics;
    private IReadOnlyCollection<string>? _retainedTopics;

    public OffsetTopicIdRequestMap(ClusterMetadata metadata, int topicCount, IReadOnlyCollection<string>? retainedTopics = null)
    {
        _metadata = metadata;
        _retainedTopics = retainedTopics;
        _unmatchedTopics = new Dictionary<Guid, string>(topicCount);
        _requestSnapshot = retainedTopics is null ? metadata.CaptureSnapshot() : metadata.RetainOffsetTopics(retainedTopics);
    }

    public void Dispose()
    {
        if (_retainedTopics is not null)
        {
            _metadata.ReleaseOffsetTopics(_retainedTopics);
            _retainedTopics = null;
        }
    }

    public Guid AddTopic(string topicName, string operation, IEnumerable<string>? requestedTopics = null)
    {
        if (!_requestSnapshot.Topics.TryGetValue(topicName, out TopicInfo? topic)
            || topic.TopicId == Guid.Empty)
        {
            string message = $"{operation} requires a topic ID for '{topicName}', but metadata has no current mapping";
            if (requestedTopics is not null)
            {
                throw new MissingOffsetTopicIdsException(message, requestedTopics.ToArray());
            }

            throw CreateUnknownTopicIdException(message);
        }

        if (!_unmatchedTopics.TryAdd(topic.TopicId, topicName))
        {
            throw CreateUnknownTopicIdException(
                $"{operation} metadata maps more than one requested topic to ID '{topic.TopicId}'");
        }

        return topic.TopicId;
    }

    public string MatchResponseTopic(
        Guid topicId,
        ClusterMetadataSnapshot responseSnapshot,
        string operation,
        bool responseMismatchIsRetriable)
    {
        if (topicId == Guid.Empty || !_unmatchedTopics.Remove(topicId, out string? topicName))
        {
            throw CreateResponseMismatchException(
                $"{operation} response contained an unknown, duplicate, or unrequested topic ID '{topicId}'",
                responseMismatchIsRetriable);
        }

        if (!responseSnapshot.Topics.TryGetValue(topicName, out TopicInfo? currentTopic)
            || currentTopic.TopicId != topicId
            || !responseSnapshot.TopicsById.TryGetValue(topicId, out TopicInfo? currentTopicById)
            || !string.Equals(currentTopicById.Name, topicName, StringComparison.Ordinal))
        {
            throw CreateResponseMismatchException(
                $"{operation} topic ID for '{topicName}' changed while the request was in flight",
                responseMismatchIsRetriable);
        }

        return topicName;
    }

    public ClusterMetadataSnapshot CaptureResponseSnapshot()
    {
        return _metadata.CaptureSnapshot();
    }

    private static KafkaException CreateUnknownTopicIdException(string message)
    {
        return new(ErrorCode.UnknownTopicId, message);
    }

    private static KafkaException CreateResponseMismatchException(string message, bool isRetriable)
    {
        return new(ErrorCode.UnknownTopicId, message, isRetriable);
    }
}

/// <summary>
/// The offset request can name topics outside the consumer subscription. Keep the names for
/// retry before releasing the coordinator's pooled request groups.
/// </summary>
internal sealed class MissingOffsetTopicIdsException(string message, string[] topics)
    : KafkaException(Protocol.ErrorCode.UnknownTopicId, message)
{
    internal string[] Topics
    {
        get;
    } = topics;
}
