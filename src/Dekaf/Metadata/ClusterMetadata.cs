using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Metadata;

/// <summary>
/// Per-topic leader view used by the built-in sticky partitioners. It is built lazily, once per
/// metadata snapshot and topic, the first time a producer rotates its sticky partition, so
/// consumers, admin clients and snapshot rebuilds never pay for it.
/// </summary>
internal sealed class TopicLeaderIndex
{
    private readonly TopicInfo _topic;
    private readonly IReadOnlyDictionary<int, BrokerNode> _brokers;
    private Dictionary<string, int[]>? _partitionsByRack;

    public TopicLeaderIndex(TopicInfo topic, IReadOnlyDictionary<int, BrokerNode> brokers)
    {
        _topic = topic;
        _brokers = brokers;
        PartitionCount = topic.PartitionCount;
        AvailablePartitions = BuildAvailablePartitions(topic, brokers);
    }

    public int PartitionCount
    {
        get;
    }

    /// <summary>
    /// Partitions whose leader is a known broker, matching Java's
    /// <c>Cluster.availablePartitionsForTopic</c>. Empty when every partition, or no partition,
    /// has a leader: in both cases the caller chooses from all partitions.
    /// </summary>
    public int[] AvailablePartitions
    {
        get;
    }

    /// <summary>
    /// Leader rack to partition indices. Built on first use, so only rack-aware producers pay for it.
    /// </summary>
    public Dictionary<string, int[]> PartitionsByRack
        => Volatile.Read(ref _partitionsByRack) ?? InitializePartitionsByRack();

    internal bool IsPartitionsByRackBuiltForTest => Volatile.Read(ref _partitionsByRack) is not null;

    private Dictionary<string, int[]> InitializePartitionsByRack()
    {
        Dictionary<string, int[]> built = BuildPartitionsByRack(_topic, _brokers);
        return Interlocked.CompareExchange(ref _partitionsByRack, built, null) ?? built;
    }

    private static int[] BuildAvailablePartitions(TopicInfo topic, IReadOnlyDictionary<int, BrokerNode> brokers)
    {
        IReadOnlyList<PartitionInfo> partitions = topic.Partitions;
        int availableCount = 0;
        for (int i = 0; i < partitions.Count; i++)
        {
            if (HasKnownLeader(partitions[i], partitions.Count, brokers))
            {
                availableCount++;
            }
        }

        if (availableCount == 0 || availableCount == partitions.Count)
        {
            return [];
        }

        int[] available = new int[availableCount];
        int index = 0;
        for (int i = 0; i < partitions.Count; i++)
        {
            if (HasKnownLeader(partitions[i], partitions.Count, brokers))
            {
                available[index++] = partitions[i].PartitionIndex;
            }
        }

        return available;
    }

    // Partitioners index per-partition state by partition number, so an index outside
    // [0, PartitionCount) from malformed metadata is never a candidate.
    private static bool HasKnownLeader(
        PartitionInfo partition,
        int partitionCount,
        IReadOnlyDictionary<int, BrokerNode> brokers)
    {
        return (uint)partition.PartitionIndex < (uint)partitionCount && brokers.ContainsKey(partition.LeaderId);
    }

    private static Dictionary<string, int[]> BuildPartitionsByRack(
        TopicInfo topic,
        IReadOnlyDictionary<int, BrokerNode> brokers)
    {
        var builders = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        IReadOnlyList<PartitionInfo> partitions = topic.Partitions;
        for (int i = 0; i < partitions.Count; i++)
        {
            PartitionInfo partition = partitions[i];
            if ((uint)partition.PartitionIndex >= (uint)partitions.Count
                || !brokers.TryGetValue(partition.LeaderId, out BrokerNode? leader))
            {
                continue;
            }

            string? rack = leader.Rack;
            if (rack is not { Length: > 0 })
            {
                continue;
            }

            if (!builders.TryGetValue(rack, out List<int>? rackPartitions))
            {
                builders[rack] = rackPartitions = [];
            }

            rackPartitions.Add(partition.PartitionIndex);
        }

        var partitionsByRack = new Dictionary<string, int[]>(builders.Count, StringComparer.Ordinal);
        foreach ((string? rack, List<int>? rackPartitions) in builders)
        {
            partitionsByRack[rack] = rackPartitions.ToArray();
        }

        return partitionsByRack;
    }
}

/// <summary>
/// Immutable snapshot of cluster metadata.
/// Using an immutable snapshot with volatile reference swap eliminates lock overhead on reads.
/// Reads are lock-free (simple volatile read), writes create a new snapshot and atomically swap.
/// </summary>
internal sealed class ClusterMetadataSnapshot
{
    public static readonly ClusterMetadataSnapshot Empty = new(
        null, -1, default,
        new Dictionary<int, BrokerNode>(),
        new Dictionary<string, TopicInfo>(),
        new Dictionary<Guid, TopicInfo>());

    public string? ClusterId
    {
        get;
    }
    public int ControllerId
    {
        get;
    }
    public DateTimeOffset LastRefreshed
    {
        get;
    }
    public IReadOnlyDictionary<int, BrokerNode> Brokers
    {
        get;
    }
    public IReadOnlyDictionary<string, TopicInfo> Topics
    {
        get;
    }
    public IReadOnlyDictionary<Guid, TopicInfo> TopicsById
    {
        get;
    }

    /// <summary>
    /// Reverse index: broker node ID → list of TopicPartitions led by that broker.
    /// Built at snapshot creation time so the sender loop's drain algorithm can look up
    /// partitions for a broker in O(1) instead of scanning all topics × partitions.
    /// </summary>
    public IReadOnlyDictionary<int, IReadOnlyList<TopicPartition>> PartitionsByBroker
    {
        get;
    }

    /// <summary>
    /// Topic name → partition metadata array indexed by PartitionIndex.
    /// Built at snapshot creation time so partition-leader lookup is O(1).
    /// </summary>
    public IReadOnlyDictionary<string, PartitionInfo?[]> PartitionsByTopicIndex
    {
        get;
    }

    // Topic name → leader index. Created on the first sticky-partition rotation against this
    // snapshot; snapshots that no producer partitions against never allocate it.
    private ConcurrentDictionary<string, TopicLeaderIndex>? _leaderIndexByTopic;

    public ClusterMetadataSnapshot(
        string? clusterId,
        int controllerId,
        DateTimeOffset lastRefreshed,
        Dictionary<int, BrokerNode> brokers,
        Dictionary<string, TopicInfo> topics,
        Dictionary<Guid, TopicInfo> topicsById)
    {
        ClusterId = clusterId;
        ControllerId = controllerId;
        LastRefreshed = lastRefreshed;
        Brokers = brokers;
        Topics = topics;
        TopicsById = topicsById;
        PartitionsByBroker = BuildPartitionsByBroker(topics);
        PartitionsByTopicIndex = BuildPartitionsByTopicIndex(topics);
    }

    /// <summary>
    /// Gets the leader index for a topic, building it on first use for this snapshot.
    /// </summary>
    public TopicLeaderIndex? GetLeaderIndex(string topicName)
    {
        ConcurrentDictionary<string, TopicLeaderIndex> cache = Volatile.Read(ref _leaderIndexByTopic) ?? InitializeLeaderIndexCache();
        if (cache.TryGetValue(topicName, out TopicLeaderIndex? index))
        {
            return index;
        }

        return Topics.TryGetValue(topicName, out TopicInfo? topic)
            ? cache.GetOrAdd(topicName, new TopicLeaderIndex(topic, Brokers))
            : null;
    }

    internal bool HasLeaderIndexCacheForTest => Volatile.Read(ref _leaderIndexByTopic) is not null;

    private ConcurrentDictionary<string, TopicLeaderIndex> InitializeLeaderIndexCache()
    {
        var created = new ConcurrentDictionary<string, TopicLeaderIndex>(StringComparer.Ordinal);
        return Interlocked.CompareExchange(ref _leaderIndexByTopic, created, null) ?? created;
    }

    private static Dictionary<int, IReadOnlyList<TopicPartition>> BuildPartitionsByBroker(
        Dictionary<string, TopicInfo> topics)
    {
        var builder = new Dictionary<int, List<TopicPartition>>();
        foreach (TopicInfo topic in topics.Values)
        {
            foreach (PartitionInfo partition in topic.Partitions)
            {
                if (!builder.TryGetValue(partition.LeaderId, out List<TopicPartition>? list))
                {
                    builder[partition.LeaderId] = list = [];
                }

                list.Add(new TopicPartition(topic.Name, partition.PartitionIndex));
            }
        }

        // Freeze mutable lists into arrays for the immutable snapshot
        var result = new Dictionary<int, IReadOnlyList<TopicPartition>>(builder.Count);
        foreach ((int key, List<TopicPartition>? list) in builder)
        {
            result[key] = list.ToArray();
        }

        return result;
    }

    private static Dictionary<string, PartitionInfo?[]> BuildPartitionsByTopicIndex(
        Dictionary<string, TopicInfo> topics)
    {
        var result = new Dictionary<string, PartitionInfo?[]>(topics.Count);
        foreach (TopicInfo topic in topics.Values)
        {
            int maxPartitionIndex = -1;
            foreach (PartitionInfo partition in topic.Partitions)
            {
                if (partition.PartitionIndex > maxPartitionIndex)
                {
                    maxPartitionIndex = partition.PartitionIndex;
                }
            }

            if (maxPartitionIndex < 0)
            {
                result[topic.Name] = [];
                continue;
            }

            var partitionsByIndex = new PartitionInfo?[maxPartitionIndex + 1];
            foreach (PartitionInfo partition in topic.Partitions)
            {
                if ((uint)partition.PartitionIndex < (uint)partitionsByIndex.Length)
                {
                    partitionsByIndex[partition.PartitionIndex] = partition;
                }
            }

            result[topic.Name] = partitionsByIndex;
        }

        return result;
    }
}

/// <summary>
/// Represents the current state of cluster metadata.
/// Uses an immutable snapshot pattern for lock-free reads (~100ns faster per lookup).
/// Writes atomically swap to a new snapshot, ensuring readers always see consistent state.
/// </summary>
public sealed class ClusterMetadata
{
    internal int? ProducerTopicIdleMs
    {
        get; set;
    }

    private volatile ClusterMetadataSnapshot _snapshot = ClusterMetadataSnapshot.Empty;
    private readonly object _writeLock = new(); // Only needed for concurrent writes (rare)

    private List<IReadOnlyCollection<string>>? _inFlightOffsetTopics;

    internal void RetainOffsetTopics(IReadOnlyCollection<string> topics)
    {
        lock (_writeLock)
        {
            (_inFlightOffsetTopics ??= []).Add(topics);
        }
    }

    internal void ReleaseOffsetTopics(IReadOnlyCollection<string> topics)
    {
        lock (_writeLock)
        {
            _inFlightOffsetTopics!.Remove(topics);
        }
    }

    // Cold recovery paths can couple leader validation to dependent state updates.
    // Never await or call consumer code from a metadata writer while holding this lock.
    internal object UpdateLock => _writeLock;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ClusterMetadataSnapshot CaptureSnapshot()
    {
        return _snapshot;
    }

    /// <summary>
    /// Cluster ID.
    /// </summary>
    public string? ClusterId
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return _snapshot.ClusterId;
        }
    }

    /// <summary>
    /// Controller broker ID.
    /// </summary>
    public int ControllerId
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return _snapshot.ControllerId;
        }
    }

    /// <summary>
    /// When the metadata was last refreshed.
    /// </summary>
    public DateTimeOffset LastRefreshed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return _snapshot.LastRefreshed;
        }
    }

    /// <summary>
    /// Gets all brokers in the cluster.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IReadOnlyList<BrokerNode> GetBrokers()
    {
        ClusterMetadataSnapshot snapshot = _snapshot;
        // Pre-allocate exact size to avoid list resizing allocations
        var result = new BrokerNode[snapshot.Brokers.Count];
        int index = 0;
        foreach (BrokerNode broker in snapshot.Brokers.Values)
        {
            result[index++] = broker;
        }

        return result;
    }

    /// <summary>
    /// Gets a broker by ID.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BrokerNode? GetBroker(int brokerId)
    {
        return _snapshot.Brokers.TryGetValue(brokerId, out BrokerNode? broker) ? broker : null;
    }

    /// <summary>
    /// Gets all TopicPartitions led by the given broker, using the pre-built reverse index.
    /// Returns an empty list if the broker has no partitions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal IReadOnlyList<TopicPartition> GetPartitionsForBroker(int brokerId)
    {
        return _snapshot.PartitionsByBroker.TryGetValue(brokerId, out IReadOnlyList<TopicPartition>? partitions)
            ? partitions
            : Array.Empty<TopicPartition>();
    }

    /// <summary>
    /// Gets the immutable partition-index cache for leaders in a rack.
    /// </summary>
    internal int[] GetPartitionsForRack(string topicName, string rack, int partitionCount)
    {
        TopicLeaderIndex? leaderIndex = _snapshot.GetLeaderIndex(topicName);
        return leaderIndex is not null
            && leaderIndex.PartitionCount == partitionCount
            && leaderIndex.PartitionsByRack.TryGetValue(rack, out int[]? partitions)
                ? partitions
                : Array.Empty<int>();
    }

    /// <summary>
    /// Gets the partitions that have a leader. Returns an empty array when every partition, or
    /// no partition, has a leader, or when the cached partition count differs; callers then
    /// choose from all partitions.
    /// </summary>
    internal int[] GetAvailablePartitions(string topicName, int partitionCount)
    {
        TopicLeaderIndex? leaderIndex = _snapshot.GetLeaderIndex(topicName);
        return leaderIndex is not null && leaderIndex.PartitionCount == partitionCount
            ? leaderIndex.AvailablePartitions
            : Array.Empty<int>();
    }

    /// <summary>
    /// Gets partition metadata by topic and partition index.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal PartitionInfo? GetPartitionInfo(string topicName, int partition)
    {
        return GetPartitionInfo(_snapshot, topicName, partition);
    }

    /// <summary>
    /// Gets all known topics.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IReadOnlyList<TopicInfo> GetTopics()
    {
        ClusterMetadataSnapshot snapshot = _snapshot;
        // Pre-allocate exact size to avoid list resizing allocations
        var result = new TopicInfo[snapshot.Topics.Count];
        int index = 0;
        foreach (TopicInfo topic in snapshot.Topics.Values)
        {
            result[index++] = topic;
        }

        return result;
    }

    /// <summary>
    /// Gets topic metadata by name.
    /// Lock-free: simple volatile read of immutable snapshot.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TopicInfo? GetTopic(string topicName)
    {
        return _snapshot.Topics.TryGetValue(topicName, out TopicInfo? topic) ? topic : null;
    }

    /// <summary>
    /// Gets topic metadata by ID.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TopicInfo? GetTopic(Guid topicId)
    {
        return _snapshot.TopicsById.TryGetValue(topicId, out TopicInfo? topic) ? topic : null;
    }

    /// <summary>
    /// Gets the leader broker for a partition.
    /// Lock-free: reads from immutable snapshot.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BrokerNode? GetPartitionLeader(string topicName, int partition)
    {
        return GetPartitionLeader(_snapshot, topicName, partition);
    }

    internal static BrokerNode? GetPartitionLeader(ClusterMetadataSnapshot snapshot, string topicName, int partition)
    {
        PartitionInfo? partitionInfo = GetPartitionInfo(snapshot, topicName, partition);

        if (partitionInfo is null)
        {
            return null;
        }

        return snapshot.Brokers.TryGetValue(partitionInfo.LeaderId, out BrokerNode? broker) ? broker : null;
    }

    /// <summary>
    /// Updates a single partition leader from inline Produce/Fetch response metadata.
    /// The update is accepted only when the leader epoch advances the cached view.
    /// </summary>
    internal bool TryUpdatePartitionLeader(
        string topicName,
        int partition,
        int leaderId,
        int leaderEpoch,
        BrokerNode? leaderEndpoint)
    {
        if (leaderId < 0 || leaderEpoch < 0)
        {
            return false;
        }

        lock (_writeLock)
        {
            ClusterMetadataSnapshot existing = _snapshot;
            if (!existing.Topics.TryGetValue(topicName, out TopicInfo? topic))
            {
                return false;
            }

            PartitionInfo? currentPartition = GetPartitionInfo(existing, topicName, partition);
            if (currentPartition is null)
            {
                return false;
            }

            if (currentPartition.LeaderEpoch >= 0 && leaderEpoch <= currentPartition.LeaderEpoch)
            {
                return false;
            }

            var brokers = existing.Brokers.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value);
            if (leaderEndpoint is not null)
            {
                if (leaderEndpoint.NodeId != leaderId)
                {
                    return false;
                }

                brokers[leaderEndpoint.NodeId] = leaderEndpoint;
            }
            else if (!brokers.ContainsKey(leaderId))
            {
                return false;
            }

            var partitions = new PartitionInfo[topic.Partitions.Count];
            bool updated = false;
            for (int i = 0; i < topic.Partitions.Count; i++)
            {
                PartitionInfo existingPartition = topic.Partitions[i];
                if (existingPartition.PartitionIndex != partition)
                {
                    partitions[i] = existingPartition;
                    continue;
                }

                partitions[i] = new PartitionInfo
                {
                    PartitionIndex = existingPartition.PartitionIndex,
                    LeaderId = leaderId,
                    LeaderEpoch = leaderEpoch,
                    ReplicaNodes = existingPartition.ReplicaNodes,
                    IsrNodes = existingPartition.IsrNodes,
                    OfflineReplicas = existingPartition.OfflineReplicas,
                    ErrorCode = existingPartition.ErrorCode
                };
                updated = true;
            }

            if (!updated)
            {
                return false;
            }

            var topics = existing.Topics.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value);
            var topicsById = existing.TopicsById.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value);
            var updatedTopic = new TopicInfo
            {
                ProducerActivity = topic.ProducerActivity,
                Name = topic.Name,
                TopicId = topic.TopicId,
                ErrorCode = topic.ErrorCode,
                IsInternal = topic.IsInternal,
                Partitions = partitions
            };

            topics[topicName] = updatedTopic;
            if (updatedTopic.TopicId != Guid.Empty)
            {
                topicsById[updatedTopic.TopicId] = updatedTopic;
            }

            _snapshot = new ClusterMetadataSnapshot(
                existing.ClusterId,
                existing.ControllerId,
                DateTimeOffset.UtcNow,
                brokers,
                topics,
                topicsById);

            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PartitionInfo? GetPartitionInfo(
        ClusterMetadataSnapshot snapshot,
        string topicName,
        int partition)
    {
        if (!snapshot.PartitionsByTopicIndex.TryGetValue(topicName, out PartitionInfo?[]? partitionsByIndex))
        {
            return null;
        }

        return (uint)partition < (uint)partitionsByIndex.Length
            ? partitionsByIndex[partition]
            : null;
    }

    /// <summary>
    /// Updates metadata from a MetadataResponse.
    /// Creates a new immutable snapshot and atomically swaps the reference.
    /// </summary>
    /// <param name="response">The metadata response from the broker.</param>
    /// <param name="mergeTopics">
    /// When true, merges response topics into the existing snapshot (preserving metadata for
    /// topics not in the response). When false, replaces the entire snapshot.
    /// Use merge mode for topic-specific metadata requests so that previously cached topic
    /// metadata is not lost. This matches the Java client's incremental metadata update behavior.
    /// </param>
    public void Update(MetadataResponse response, bool mergeTopics = false)
    {
        Update(response, mergeTopics, scope: null);
    }

    internal void Update(MetadataResponse response, bool mergeTopics, IReadOnlyList<MetadataRequestTopic>? scope,
        IEnumerable<string>? retainedTopics = null)
    {
        // Build broker dictionary outside the lock (pure transformation, no shared state)
        var brokers = new Dictionary<int, BrokerNode>(response.Brokers.Count);
        foreach (BrokerMetadata broker in response.Brokers)
        {
            brokers[broker.NodeId] = new BrokerNode
            {
                NodeId = broker.NodeId,
                Host = broker.Host,
                Port = broker.Port,
                Rack = broker.Rack
            };
        }

        if (mergeTopics)
        {
            // Merge mode: the snapshot read must happen inside the lock to prevent TOCTOU —
            // two concurrent merge calls reading _snapshot outside the lock could each build
            // a merged dictionary from the same base, and the second swap would lose the
            // first call's topics.
            lock (_writeLock)
            {
                ClusterMetadataSnapshot existing = _snapshot;
                var topics = new Dictionary<string, TopicInfo>(existing.Topics.Count + response.Topics.Count);
                var topicsById = new Dictionary<Guid, TopicInfo>(existing.TopicsById.Count + response.Topics.Count);

                foreach ((string? name, TopicInfo? info) in existing.Topics)
                {
                    topics[name] = info;
                }

                foreach ((Guid id, TopicInfo? info) in existing.TopicsById)
                {
                    topicsById[id] = info;
                }

                AddResponseTopics(response, topics, topicsById, existing, brokers);

                _snapshot = new ClusterMetadataSnapshot(
                    response.ClusterId,
                    response.ControllerId,
                    DateTimeOffset.UtcNow,
                    brokers,
                    topics,
                    topicsById);
            }
        }
        else
        {
            lock (_writeLock)
            {
                ClusterMetadataSnapshot existing = _snapshot;
                var topics = new Dictionary<string, TopicInfo>(response.Topics.Count);
                var topicsById = new Dictionary<Guid, TopicInfo>();

                if (retainedTopics is not null)
                {
                    foreach (string name in retainedTopics)
                    {
                        if (!existing.Topics.TryGetValue(name, out TopicInfo? retained))
                        {
                            continue;
                        }

                        topics[name] = retained;
                        if (existing.TopicsById.TryGetValue(retained.TopicId, out TopicInfo? byId) && byId.Name == name)
                        {
                            topicsById[retained.TopicId] = retained;
                        }
                    }
                }

                CopyInFlightOffsetTopics(scope, existing, topics, topicsById);
                AddResponseTopics(response, topics, topicsById, existing, brokers);

                _snapshot = new ClusterMetadataSnapshot(
                    response.ClusterId,
                    response.ControllerId,
                    DateTimeOffset.UtcNow,
                    brokers,
                    topics,
                    topicsById);
            }
        }
    }

    private void CopyInFlightOffsetTopics(
        IReadOnlyList<MetadataRequestTopic>? scope,
        ClusterMetadataSnapshot existing,
        Dictionary<string, TopicInfo> topics,
        Dictionary<Guid, TopicInfo> topicsById)
    {
        if (scope is null || _inFlightOffsetTopics is not { Count: > 0 })
        {
            return;
        }

        // Check at publication time: an offset request may have started after the refresh was sent.
        foreach (IReadOnlyCollection<string> group in _inFlightOffsetTopics)
        {
            foreach (string name in group)
            {
                if (existing.Topics.TryGetValue(name, out TopicInfo? retained)
                    && existing.TopicsById.TryGetValue(retained.TopicId, out TopicInfo? byId)
                    && byId.Name == name)
                {
                    topics[name] = retained;
                    topicsById[retained.TopicId] = retained;
                }
            }
        }

        // The broker's response is authoritative for every requested name, even an omitted one.
        foreach (MetadataRequestTopic requested in scope)
        {
            if (requested.Name is { } name && topics.Remove(name, out TopicInfo? retained))
            {
                topicsById.Remove(retained.TopicId);
            }
        }
    }

    /// <summary>
    /// Adds topics from a MetadataResponse into the given dictionaries.
    /// </summary>
    private void AddResponseTopics(
        MetadataResponse response,
        Dictionary<string, TopicInfo> topics,
        Dictionary<Guid, TopicInfo> topicsById,
        ClusterMetadataSnapshot existing,
        Dictionary<int, BrokerNode> brokers)
    {
        foreach (TopicMetadata topic in response.Topics)
        {
            // A lookup by ID returns a null name (decoded as empty) for an unknown ID.
            if (topic.Name.Length == 0 && topic.TopicId != Guid.Empty)
            {
                continue;
            }

            bool topicIdentityUnchanged = existing.Topics.TryGetValue(topic.Name, out TopicInfo? existingTopic)
                && existingTopic.TopicId == topic.TopicId;
            if (topics.TryGetValue(topic.Name, out TopicInfo? replacedTopic)
                && replacedTopic.TopicId != Guid.Empty
                && replacedTopic.TopicId != topic.TopicId)
            {
                topicsById.Remove(replacedTopic.TopicId);
            }

            // Use explicit loop instead of LINQ Select to avoid enumerator allocation
            var partitions = new List<PartitionInfo>(topic.Partitions.Count);
            foreach (PartitionMetadata p in topic.Partitions)
            {
                PartitionInfo? existingPartition = GetPartitionInfo(existing, topic.Name, p.PartitionIndex);
                if (topicIdentityUnchanged
                    && existingPartition is not null
                    && ShouldPreserveExistingPartition(existingPartition, p))
                {
                    // Routing keeps the cached leader, but record whether this response reported
                    // the partition leaderless so readiness waits do not treat it as ready.
                    bool latestReportedNoLeader = p.LeaderId < 0 || p.ErrorCode == ErrorCode.LeaderNotAvailable;
                    partitions.Add(existingPartition.LatestRefreshReportedNoLeader == latestReportedNoLeader
                        ? existingPartition
                        : existingPartition.WithLatestRefreshReportedNoLeader(latestReportedNoLeader));
                    EnsureBrokerPresent(brokers, existing, existingPartition.LeaderId);
                    continue;
                }

                partitions.Add(new PartitionInfo
                {
                    PartitionIndex = p.PartitionIndex,
                    LeaderId = p.LeaderId,
                    LeaderEpoch = p.LeaderEpoch,
                    ReplicaNodes = p.ReplicaNodes,
                    IsrNodes = p.IsrNodes,
                    OfflineReplicas = p.OfflineReplicas,
                    ErrorCode = p.ErrorCode
                });
            }

            ProducerTopicActivity? activity = existingTopic?.ProducerActivity;
            if (ProducerTopicIdleMs is int idleMs && (activity is null || activity.IsExpired))
            {
                activity = new ProducerTopicActivity(idleMs, MonotonicClock.GetMilliseconds());
            }

            var topicInfo = new TopicInfo
            {
                ProducerActivity = activity,
                Name = topic.Name,
                TopicId = topic.TopicId,
                ErrorCode = topic.ErrorCode,
                IsInternal = topic.IsInternal,
                Partitions = partitions
            };

            topics[topic.Name] = topicInfo;
            if (topic.TopicId != Guid.Empty)
            {
                topicsById[topic.TopicId] = topicInfo;
            }
        }
    }

    private static bool ShouldPreserveExistingPartition(PartitionInfo existing, PartitionMetadata incoming)
    {
        if (existing.LeaderEpoch < 0)
        {
            return false;
        }

        if (incoming.LeaderEpoch >= 0)
        {
            return incoming.LeaderEpoch < existing.LeaderEpoch
                || (incoming.LeaderEpoch == existing.LeaderEpoch && incoming.LeaderId != existing.LeaderId);
        }

        return true;
    }

    private static void EnsureBrokerPresent(
        Dictionary<int, BrokerNode> brokers,
        ClusterMetadataSnapshot existing,
        int leaderId)
    {
        if (leaderId >= 0
            && !brokers.ContainsKey(leaderId)
            && existing.Brokers.TryGetValue(leaderId, out BrokerNode? broker))
        {
            brokers[leaderId] = broker;
        }
    }
}

/// <summary>
/// Represents a broker node.
/// </summary>
public sealed class BrokerNode
{
    public required int NodeId
    {
        get; init;
    }
    public required string Host
    {
        get; init;
    }
    public required int Port
    {
        get; init;
    }
    public string? Rack
    {
        get; init;
    }

    public override string ToString()
    {
        return $"Broker({NodeId}, {Host}:{Port})";
    }
}

/// <summary>
/// Represents topic metadata.
/// </summary>
public sealed class TopicInfo
{
    internal ProducerTopicActivity? ProducerActivity
    {
        get; init;
    }

    public required string Name
    {
        get; init;
    }
    public Guid TopicId
    {
        get; init;
    }
    public ErrorCode ErrorCode
    {
        get; init;
    }
    public bool IsInternal
    {
        get; init;
    }
    public required IReadOnlyList<PartitionInfo> Partitions
    {
        get; init;
    }

    /// <summary>
    /// Gets the number of partitions.
    /// </summary>
    public int PartitionCount => Partitions.Count;
}

/// <summary>
/// Represents partition metadata.
/// </summary>
public sealed class PartitionInfo
{
    public required int PartitionIndex
    {
        get; init;
    }
    public required int LeaderId
    {
        get; init;
    }
    public int LeaderEpoch
    {
        get; init;
    } = -1;
    public required IReadOnlyList<int> ReplicaNodes
    {
        get; init;
    }
    public required IReadOnlyList<int> IsrNodes
    {
        get; init;
    }
    public IReadOnlyList<int>? EligibleLeaderReplicas
    {
        get; init;
    }
    public IReadOnlyList<int>? LastKnownElr
    {
        get; init;
    }
    public IReadOnlyList<int>? OfflineReplicas
    {
        get; init;
    }
    public ErrorCode ErrorCode
    {
        get; init;
    }

    /// <summary>
    /// True when the cache kept this partition's earlier leader over the latest Metadata response
    /// (same leader epoch or unknown epoch) although that response reported no leader
    /// (<c>LeaderId</c> -1 or <c>LEADER_NOT_AVAILABLE</c>). Routing still uses
    /// <see cref="LeaderId"/>; readiness checks treat the partition as not ready.
    /// </summary>
    internal bool LatestRefreshReportedNoLeader
    {
        get; init;
    }

    internal PartitionInfo WithLatestRefreshReportedNoLeader(bool value)
    {
        return new PartitionInfo
        {
            PartitionIndex = PartitionIndex,
            LeaderId = LeaderId,
            LeaderEpoch = LeaderEpoch,
            ReplicaNodes = ReplicaNodes,
            IsrNodes = IsrNodes,
            EligibleLeaderReplicas = EligibleLeaderReplicas,
            LastKnownElr = LastKnownElr,
            OfflineReplicas = OfflineReplicas,
            ErrorCode = ErrorCode,
            LatestRefreshReportedNoLeader = value
        };
    }
}
