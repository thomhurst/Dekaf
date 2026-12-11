using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Consumer;

internal sealed class FetchSessionHandler
{
    private const int LegacySessionEpoch = -1;
    private const int InitialSessionEpoch = 0;
    private const int FirstIncrementalEpoch = 1;

    private int _sessionId;
    private int _nextEpoch;
    private Dictionary<TopicPartition, CachedPartitionData> _sessionPartitions = [];
    private Dictionary<TopicPartition, CachedPartitionData> _lastDesiredPartitions = [];
    private ClusterMetadataSnapshot? _sessionMetadataSnapshot;
    private ClusterMetadataSnapshot? _responseMetadataSnapshot;
    private ClusterMetadataSnapshot? _lastBuildMetadataSnapshot;
    private bool _lastBuildWasFull;
    // True from a build until a successful response moves its partitions into the session.
    private bool _hasUnappliedDesiredPartitions;
    // Incremental request scratch, reused by every build: the topic list a build returns, the
    // per-topic changed partition lists, and topic entries for topics where only some changed.
    private readonly List<FetchRequestTopic> _changedTopics = [];
    private readonly List<List<FetchRequestPartition>> _changedPartitionLists = [];
    private int _changedPartitionListsInUse;
    private readonly List<FetchRequestTopic> _partialTopics = [];
    private int _partialTopicsInUse;
    private int _consecutiveSessionResets;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        return _gate.WaitAsync(cancellationToken);
    }

    public void Release()
    {
        _gate.Release();
    }

    public bool HasActiveSession => _sessionId != 0;

    /// <summary>
    /// Session rejections (<see cref="ErrorCode.FetchSessionIdNotFound"/> or
    /// <see cref="ErrorCode.InvalidFetchSessionEpoch"/>) since the broker last accepted a fetch.
    /// The first is a routine cache eviction; a repeat means the new full session did not take.
    /// </summary>
    public int ConsecutiveSessionResets => _consecutiveSessionResets;

    public FetchSessionBuildResult Build(IReadOnlyList<FetchRequestTopic> desiredTopics, ClusterMetadata? clusterMetadata)
    {
        return BuildCore(desiredTopics, clusterMetadata?.CaptureSnapshot());
    }

    public FetchSessionBuildResult BuildFromSnapshot(
        IReadOnlyList<FetchRequestTopic> desiredTopics,
        ClusterMetadataSnapshot metadataSnapshot)
    {
        return BuildCore(desiredTopics, metadataSnapshot);
    }

    private FetchSessionBuildResult BuildCore(
        IReadOnlyList<FetchRequestTopic> desiredTopics,
        ClusterMetadataSnapshot? metadataSnapshot)
    {
        _responseMetadataSnapshot = _sessionMetadataSnapshot;
        _lastBuildMetadataSnapshot = metadataSnapshot;

        // A request is full when there is no session, or the session needs a new epoch 0.
        bool isFull = _sessionId == 0 || _nextEpoch == InitialSessionEpoch;
        Dictionary<TopicPartition, CachedPartitionData> desiredPartitions = _lastDesiredPartitions;
        desiredPartitions.Clear();
        _hasUnappliedDesiredPartitions = true;
        ResetChangedTopics();

        for (int topicIndex = 0; topicIndex < desiredTopics.Count; topicIndex++)
        {
            FetchRequestTopic topic = desiredTopics[topicIndex];
            string topicName = ResolveTopicName(topic, metadataSnapshot);
            IReadOnlyList<FetchRequestPartition> partitions = topic.Partitions;
            List<FetchRequestPartition>? changed = isFull ? null : RentChangedPartitionList();

            for (int partitionIndex = 0; partitionIndex < partitions.Count; partitionIndex++)
            {
                FetchRequestPartition partition = partitions[partitionIndex];
                var tp = new TopicPartition(topicName, partition.Partition);
                var desired = CachedPartitionData.From(partition);
                desiredPartitions[tp] = desired;

                if (changed is not null
                    && (!_sessionPartitions.TryGetValue(tp, out CachedPartitionData cached) || cached != desired))
                {
                    changed.Add(partition);
                }
            }

            if (changed is not null)
            {
                AddChangedTopic(topic, topicName, changed, partitions.Count);
            }
        }

        if (desiredPartitions.Count == 0 && _sessionId != 0)
        {
            return Close();
        }

        if (isFull)
        {
            _lastBuildWasFull = true;
            return new FetchSessionBuildResult(
                _sessionId,
                InitialSessionEpoch,
                desiredTopics,
                ForgottenTopicsData: null,
                IsFull: true);
        }

        List<ForgottenTopic>? forgotten = BuildForgottenTopicsData(desiredPartitions, metadataSnapshot);
        _lastBuildWasFull = false;

        return new FetchSessionBuildResult(
            _sessionId,
            _nextEpoch,
            _changedTopics,
            forgotten,
            IsFull: false);
    }

    /// <summary>
    /// Clears the incremental topic list that the previous build returned. The caller holds the
    /// session gate from build to response, so that request has been written by now.
    /// </summary>
    private void ResetChangedTopics()
    {
        _changedTopics.Clear();
        for (int i = 0; i < _changedPartitionListsInUse; i++)
        {
            _changedPartitionLists[i].Clear();
        }

        _changedPartitionListsInUse = 0;
        _partialTopicsInUse = 0;
    }

    private List<FetchRequestPartition> RentChangedPartitionList()
    {
        if (_changedPartitionListsInUse == _changedPartitionLists.Count)
        {
            _changedPartitionLists.Add([]);
        }

        return _changedPartitionLists[_changedPartitionListsInUse++];
    }

    private void AddChangedTopic(
        FetchRequestTopic topic,
        string topicName,
        List<FetchRequestPartition> changed,
        int desiredPartitionCount)
    {
        if (changed.Count == 0)
        {
            return;
        }

        // Every partition changed: the desired topic already is the incremental entry.
        if (changed.Count == desiredPartitionCount && string.Equals(topic.Topic, topicName, StringComparison.Ordinal))
        {
            _changedTopics.Add(topic);
            return;
        }

        if (_partialTopicsInUse == _partialTopics.Count)
        {
            _partialTopics.Add(new FetchRequestTopic { Partitions = changed });
        }

        FetchRequestTopic partial = _partialTopics[_partialTopicsInUse++];
        partial.Reinitialize(topicName, topic.TopicId, changed);
        _changedTopics.Add(partial);
    }

    public bool HandleResponse(FetchResponse response)
    {
        if (response.ErrorCode != ErrorCode.None)
        {
            HandleTopLevelError(response.ErrorCode);
            return false;
        }

        // A reply without a session id means the broker holds no session for us: a full
        // request was served sessionless (for example, its session cache is full) or the
        // broker closed the session. Keeping the old id would make the next request an
        // incremental one for a session that no longer exists.
        _sessionId = response.SessionId;

        if ((_lastBuildWasFull || _sessionId != 0) && _hasUnappliedDesiredPartitions)
        {
            // The broker's session now holds the last build's positions. Swap rather than copy;
            // the next build clears the old session dictionary before reusing it.
            (_sessionPartitions, _lastDesiredPartitions) = (_lastDesiredPartitions, _sessionPartitions);
            _hasUnappliedDesiredPartitions = false;
        }

        _sessionMetadataSnapshot = _lastBuildMetadataSnapshot;
        _consecutiveSessionResets = 0;

        _nextEpoch = _sessionId == 0 ? InitialSessionEpoch : NextEpoch(_nextEpoch);
        return true;
    }

    public void HandleError()
    {
        if (_sessionId == 0)
        {
            Reset();
            return;
        }

        _nextEpoch = InitialSessionEpoch;
    }

    public void Reset()
    {
        _sessionId = 0;
        _nextEpoch = InitialSessionEpoch;
        _sessionPartitions.Clear();
        _lastDesiredPartitions.Clear();
        _hasUnappliedDesiredPartitions = false;
        _sessionMetadataSnapshot = null;
        _responseMetadataSnapshot = null;
        _lastBuildMetadataSnapshot = null;
        _lastBuildWasFull = false;
    }

    public FetchSessionBuildResult Close()
    {
        int sessionId = _sessionId;
        Reset();
        return new FetchSessionBuildResult(
            sessionId,
            LegacySessionEpoch,
            Array.Empty<FetchRequestTopic>(),
            ForgottenTopicsData: null,
            IsFull: true);
    }

    private void HandleTopLevelError(ErrorCode errorCode)
    {
        if (errorCode == ErrorCode.FetchSessionIdNotFound)
        {
            Reset();
            _consecutiveSessionResets++;
            return;
        }

        if (errorCode == ErrorCode.InvalidFetchSessionEpoch)
        {
            HandleError();
            _consecutiveSessionResets++;
            return;
        }

        if (errorCode == ErrorCode.FetchSessionTopicIdError)
        {
            HandleError();
            return;
        }

        Reset();
    }

    private List<ForgottenTopic>? BuildForgottenTopicsData(
        Dictionary<TopicPartition, CachedPartitionData> desiredPartitions,
        ClusterMetadataSnapshot? metadataSnapshot)
    {
        Dictionary<string, List<int>>? forgottenPartitions = null;
        foreach (TopicPartition tp in _sessionPartitions.Keys)
        {
            if (desiredPartitions.ContainsKey(tp))
            {
                continue;
            }

            forgottenPartitions ??= [];
            if (!forgottenPartitions.TryGetValue(tp.Topic, out List<int>? partitions))
            {
                partitions = [];
                forgottenPartitions[tp.Topic] = partitions;
            }

            partitions.Add(tp.Partition);
        }

        if (forgottenPartitions is null)
        {
            return null;
        }

        var result = new List<ForgottenTopic>(forgottenPartitions.Count);
        foreach (KeyValuePair<string, List<int>> kvp in forgottenPartitions)
        {
            result.Add(new ForgottenTopic
            {
                Topic = kvp.Key,
                TopicId = metadataSnapshot is not null
                    && metadataSnapshot.Topics.TryGetValue(kvp.Key, out TopicInfo? topicInfo)
                        ? topicInfo.TopicId
                        : Guid.Empty,
                Partitions = [.. kvp.Value]
            });
        }

        return result;
    }

    public bool TryResolveResponseTopicName(Guid topicId, out string topic)
    {
        if (_responseMetadataSnapshot is not null
            && _responseMetadataSnapshot.TopicsById.TryGetValue(topicId, out TopicInfo? topicInfo))
        {
            topic = topicInfo.Name;
            return true;
        }

        topic = string.Empty;
        return false;
    }

    private static string ResolveTopicName(
        FetchRequestTopic topic,
        ClusterMetadataSnapshot? metadataSnapshot)
    {
        if (!string.IsNullOrEmpty(topic.Topic))
        {
            return topic.Topic!;
        }

        return topic.TopicId == Guid.Empty
            ? string.Empty
            : metadataSnapshot is not null
                && metadataSnapshot.TopicsById.TryGetValue(topic.TopicId, out TopicInfo? topicInfo)
                    ? topicInfo.Name
                    : string.Empty;
    }

    private static int NextEpoch(int current)
    {
        if (current == int.MaxValue)
        {
            return FirstIncrementalEpoch;
        }

        return current < FirstIncrementalEpoch ? FirstIncrementalEpoch : current + 1;
    }

    internal readonly record struct CachedPartitionData(
        long FetchOffset,
        long LogStartOffset,
        int PartitionMaxBytes,
        int CurrentLeaderEpoch,
        int LastFetchedEpoch)
    {
        public static CachedPartitionData From(FetchRequestPartition partition)
        {
            return new(
            partition.FetchOffset,
            partition.LogStartOffset,
            partition.PartitionMaxBytes,
            partition.CurrentLeaderEpoch,
            partition.LastFetchedEpoch);
        }
    }
}

internal readonly record struct FetchSessionBuildResult(
    int SessionId,
    int SessionEpoch,
    IReadOnlyList<FetchRequestTopic> Topics,
    IReadOnlyList<ForgottenTopic>? ForgottenTopicsData,
    bool IsFull);
