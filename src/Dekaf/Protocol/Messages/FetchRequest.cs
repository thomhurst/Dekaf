using System.Text;
using Dekaf.Producer;
using Dekaf.Protocol.Records;

namespace Dekaf.Protocol.Messages;

/// <summary>
/// Fetch request (API key 1).
/// Fetches records from topic partitions.
/// </summary>
public sealed class FetchRequest : IKafkaRequest<FetchResponse>, IRequestWriteSequenceTarget, Telemetry.IClientTelemetrySource
{
    Telemetry.ClientTelemetryMetricCollector? Telemetry.IClientTelemetrySource.TelemetryMetricCollector
        => (_writeSequenceSource as Telemetry.IClientTelemetrySource)?.TelemetryMetricCollector;

    // Pool to reuse FetchRequest instances across fetch cycles.
    // One instance per fetch cycle per broker, so a small pool suffices.
    private static readonly FetchRequestPool s_pool = new();
    private readonly Action _requestWriteStarted;
    private IRequestWriteSequenceSource? _writeSequenceSource;
    private long _writeSequence;

    public FetchRequest()
    {
        _requestWriteStarted = OnRequestWriteStarted;
    }

    IRequestWriteSequenceSource? IRequestWriteSequenceTarget.WriteSequenceSource
    {
        set
        {
            _writeSequenceSource = value;
        }
    }

    Action IRequestWriteSequenceTarget.RequestWriteStarted => _requestWriteStarted;
    long IRequestWriteSequenceTarget.WriteSequence => _writeSequence;

    public static ApiKey ApiKey => ApiKey.Fetch;
    public static short LowestSupportedVersion => 4;
    public static short HighestSupportedVersion => 18;
    public static bool IsFlexibleVersion(short version)
    {
        return version >= 12;
    }
    public static short GetRequestHeaderVersion(short version)
    {
        return IsFlexibleVersion(version) ? (short)2 : (short)1;
    }
    public static short GetResponseHeaderVersion(short version)
    {
        return IsFlexibleVersion(version) ? (short)1 : (short)0;
    }

    /// <summary>
    /// Cluster ID (v12+).
    /// </summary>
    public string? ClusterId
    {
        get; internal set;
    }

    /// <summary>
    /// Replica ID. -1 for normal consumers.
    /// </summary>
    public int ReplicaId
    {
        get; internal set;
    } = -1;

    /// <summary>
    /// Replica state (v15+).
    /// </summary>
    public ReplicaState? ReplicaState
    {
        get; internal set;
    }

    /// <summary>
    /// Maximum wait time in milliseconds.
    /// </summary>
    public int MaxWaitMs
    {
        get; internal set;
    }

    /// <summary>
    /// Minimum bytes to return.
    /// </summary>
    public int MinBytes
    {
        get; internal set;
    }

    /// <summary>
    /// Maximum bytes to return (v3+).
    /// </summary>
    public int MaxBytes
    {
        get; internal set;
    } = 0x7FFFFFFF;

    internal bool CheckCrcs
    {
        get; set;
    } = true;

    internal int MaxDecompressedBatchBytes
    {
        get; set;
    } = RecordBatch.DefaultMaxDecompressedBatchBytes;

    internal IResponseMemoryPool? ResponseMemoryPool
    {
        get; set;
    }

    /// <summary>
    /// Isolation level (v4+).
    /// </summary>
    public IsolationLevel IsolationLevel
    {
        get; internal set;
    } = IsolationLevel.ReadUncommitted;

    /// <summary>
    /// Fetch session ID (v7+).
    /// </summary>
    public int SessionId
    {
        get; internal set;
    }

    /// <summary>
    /// Fetch session epoch (v7+).
    /// </summary>
    public int SessionEpoch
    {
        get; internal set;
    } = -1;

    /// <summary>
    /// Topics to fetch.
    /// </summary>
    public IReadOnlyList<FetchRequestTopic> Topics
    {
        get; internal set;
    } = Array.Empty<FetchRequestTopic>();

    /// <summary>
    /// Topics to forget from the session (v7+).
    /// </summary>
    public IReadOnlyList<ForgottenTopic>? ForgottenTopicsData
    {
        get; internal set;
    }

    /// <summary>
    /// Rack ID for rack-aware fetching (v11+).
    /// </summary>
    public string? RackId
    {
        get; internal set;
    }

    /// <summary>
    /// Rents a <see cref="FetchRequest"/> from the pool.
    /// </summary>
    internal static FetchRequest Rent()
    {
        return s_pool.Rent();
    }

    /// <summary>
    /// Returns this <see cref="FetchRequest"/> to the pool for reuse.
    /// Call after the request has been serialized and sent.
    /// </summary>
    internal void ReturnToPool()
    {
        s_pool.Return(this);
    }

    private sealed class FetchRequestPool() : ObjectPool<FetchRequest>(maxPoolSize: 16)
    {
        protected override FetchRequest Create()
        {
            return new();
        }

        protected override void Reset(FetchRequest item)
        {
            item.ClusterId = null;
            item.ReplicaId = -1;
            item.ReplicaState = null;
            item.MaxWaitMs = 0;
            item.MinBytes = 0;
            item.MaxBytes = 0x7FFFFFFF;
            item.CheckCrcs = true;
            item.MaxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes;
            item.ResponseMemoryPool = null;
            item.IsolationLevel = IsolationLevel.ReadUncommitted;
            item.SessionId = 0;
            item.SessionEpoch = -1;
            item.Topics = Array.Empty<FetchRequestTopic>();
            item.ForgottenTopicsData = null;
            item.RackId = null;
            item._writeSequenceSource = null;
            item._writeSequence = 0;
        }
    }

    private void OnRequestWriteStarted()
    {
        _writeSequence = _writeSequenceSource?.NextRequestWriteSequence()
            ?? throw new InvalidOperationException("Request write sequence source is not configured.");
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        if (version < 15)
        {
            writer.WriteInt32(ReplicaId);
        }

        writer.WriteInt32(MaxWaitMs);
        writer.WriteInt32(MinBytes);
        if (version >= 3)
        {
            writer.WriteInt32(MaxBytes);
        }

        if (version >= 4)
        {
            writer.WriteInt8((sbyte)IsolationLevel);
        }

        if (version >= 7)
        {
            writer.WriteInt32(SessionId);
            writer.WriteInt32(SessionEpoch);
        }

        if (IsFlexibleVersion(version))
        {
            writer.WriteCompactArray(
                Topics,
                static (ref KafkaProtocolWriter w, FetchRequestTopic t, short v) => t.Write(ref w, v),
                version);
        }
        else
        {
            writer.WriteArray(
                Topics,
                static (ref KafkaProtocolWriter w, FetchRequestTopic t, short v) => t.Write(ref w, v),
                version);
        }

        if (version >= 7)
        {
            IReadOnlyList<ForgottenTopic> forgottenTopics = ForgottenTopicsData ?? [];
            if (IsFlexibleVersion(version))
            {
                writer.WriteCompactArray(
                    forgottenTopics,
                    static (ref KafkaProtocolWriter w, ForgottenTopic t, short v) => t.Write(ref w, v),
                    version);
            }
            else
            {
                writer.WriteArray(
                    forgottenTopics,
                    static (ref KafkaProtocolWriter w, ForgottenTopic t, short v) => t.Write(ref w, v),
                    version);
            }
        }

        if (version >= 11)
        {
            if (IsFlexibleVersion(version))
            {
                writer.WriteCompactString(RackId ?? string.Empty);
            }
            else
            {
                writer.WriteString(RackId ?? string.Empty);
            }
        }

        if (IsFlexibleVersion(version))
        {
            WriteTaggedFields(ref writer, version);
        }
    }

    private void WriteTaggedFields(ref KafkaProtocolWriter writer, short version)
    {
        string? clusterId = version >= 12 ? ClusterId : null;
        ReplicaState? replicaState = version >= 15 ? ReplicaState : null;
        writer.WriteUnsignedVarInt((clusterId is not null ? 1 : 0) + (replicaState is not null ? 1 : 0));

        if (clusterId is not null)
        {
            int byteCount = Encoding.UTF8.GetByteCount(clusterId);
            int compactSize = checked(GetUnsignedVarIntSize(byteCount + 1) + byteCount);
            writer.WriteUnsignedVarInt(0);
            writer.WriteUnsignedVarInt(compactSize);
            writer.WriteCompactString(clusterId);
        }

        if (replicaState is not null)
        {
            writer.WriteUnsignedVarInt(1);
            writer.WriteUnsignedVarInt(sizeof(int) + sizeof(long) + 1);
            replicaState.Write(ref writer, version);
        }
    }

    private static int GetUnsignedVarIntSize(int value)
    {
        return value switch
        {
            < 0x80 => 1,
            < 0x4000 => 2,
            < 0x20_0000 => 3,
            < 0x1000_0000 => 4,
            _ => 5
        };
    }
}

/// <summary>
/// Topic in a fetch request.
/// </summary>
public sealed class FetchRequestTopic
{
    private string? _topic;
    private Guid _topicId;
    private IReadOnlyList<FetchRequestPartition> _partitions = null!;

    /// <summary>
    /// Topic name.
    /// </summary>
    public string? Topic
    {
        get
        {
            return _topic;
        }
        init
        {
            _topic = value;
        }
    }

    /// <summary>
    /// Topic ID (v13+).
    /// </summary>
    public Guid TopicId
    {
        get
        {
            return _topicId;
        }
        init
        {
            _topicId = value;
        }
    }

    /// <summary>
    /// Partitions to fetch.
    /// </summary>
    public required IReadOnlyList<FetchRequestPartition> Partitions
    {
        get
        {
            return _partitions;
        }
        init
        {
            _partitions = value;
        }
    }

    /// <summary>
    /// Reuses a client-owned instance for another request. Only for instances the client created
    /// and no request still references.
    /// </summary>
    internal void Reinitialize(string? topic, Guid topicId, IReadOnlyList<FetchRequestPartition> partitions)
    {
        _topic = topic;
        _topicId = topicId;
        _partitions = partitions;
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        if (version >= 13)
        {
            writer.WriteUuid(TopicId);
        }
        else
        {
            if (FetchRequest.IsFlexibleVersion(version))
            {
                writer.WriteCompactString(Topic);
            }
            else
            {
                writer.WriteString(Topic);
            }
        }

        if (FetchRequest.IsFlexibleVersion(version))
        {
            writer.WriteCompactArray(
                Partitions,
                static (ref KafkaProtocolWriter w, FetchRequestPartition p, short v) => p.Write(ref w, v),
                version);
        }
        else
        {
            writer.WriteArray(
                Partitions,
                static (ref KafkaProtocolWriter w, FetchRequestPartition p, short v) => p.Write(ref w, v),
                version);
        }

        if (FetchRequest.IsFlexibleVersion(version))
        {
            writer.WriteEmptyTaggedFields();
        }
    }
}

/// <summary>
/// Partition in a fetch request.
/// </summary>
public sealed class FetchRequestPartition
{
    private int _partition;
    private int _currentLeaderEpoch = -1;
    private long _fetchOffset;
    private int _lastFetchedEpoch = -1;
    private long _logStartOffset = -1;
    private int _partitionMaxBytes;

    /// <summary>
    /// Partition index.
    /// </summary>
    public required int Partition
    {
        get
        {
            return _partition;
        }
        init
        {
            _partition = value;
        }
    }

    /// <summary>
    /// Current leader epoch (v9+).
    /// </summary>
    public int CurrentLeaderEpoch
    {
        get
        {
            return _currentLeaderEpoch;
        }
        init
        {
            _currentLeaderEpoch = value;
        }
    }

    /// <summary>
    /// Fetch offset.
    /// </summary>
    public required long FetchOffset
    {
        get
        {
            return _fetchOffset;
        }
        init
        {
            _fetchOffset = value;
        }
    }

    /// <summary>
    /// Last fetched epoch (v12+).
    /// </summary>
    public int LastFetchedEpoch
    {
        get
        {
            return _lastFetchedEpoch;
        }
        init
        {
            _lastFetchedEpoch = value;
        }
    }

    /// <summary>
    /// Log start offset (v5+).
    /// </summary>
    public long LogStartOffset
    {
        get
        {
            return _logStartOffset;
        }
        init
        {
            _logStartOffset = value;
        }
    }

    /// <summary>
    /// Maximum bytes to fetch for this partition.
    /// </summary>
    public required int PartitionMaxBytes
    {
        get
        {
            return _partitionMaxBytes;
        }
        init
        {
            _partitionMaxBytes = value;
        }
    }

    /// <summary>
    /// Reuses a client-owned consumer fetch entry for another request. Only for instances the
    /// client created with the follower fields at their defaults and no request still references.
    /// </summary>
    internal void Reinitialize(
        int partition,
        long fetchOffset,
        int currentLeaderEpoch,
        int lastFetchedEpoch,
        long logStartOffset,
        int partitionMaxBytes)
    {
        _partition = partition;
        _fetchOffset = fetchOffset;
        _currentLeaderEpoch = currentLeaderEpoch;
        _lastFetchedEpoch = lastFetchedEpoch;
        _logStartOffset = logStartOffset;
        _partitionMaxBytes = partitionMaxBytes;
    }

    /// <summary>
    /// Replica directory ID (v17+). Follower-fetcher field; normal consumers use the zero UUID default.
    /// </summary>
    public Guid ReplicaDirectoryId
    {
        get; internal init;
    }

    /// <summary>
    /// Follower-known high watermark (v18+). Follower-fetcher field; normal consumers use the maximum-value default.
    /// </summary>
    public long HighWatermark
    {
        get; internal init;
    } = long.MaxValue;

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        writer.WriteInt32(Partition);
        if (version >= 9)
        {
            writer.WriteInt32(CurrentLeaderEpoch);
        }

        writer.WriteInt64(FetchOffset);
        if (version >= 12)
        {
            writer.WriteInt32(LastFetchedEpoch);
        }

        if (version >= 5)
        {
            writer.WriteInt64(LogStartOffset);
        }

        writer.WriteInt32(PartitionMaxBytes);

        if (!FetchRequest.IsFlexibleVersion(version))
        {
            return;
        }

        bool hasReplicaDirectoryId = version >= 17 && ReplicaDirectoryId != Guid.Empty;
        bool hasHighWatermark = version >= 18 && HighWatermark != long.MaxValue;
        writer.WriteUnsignedVarInt((hasReplicaDirectoryId ? 1 : 0) + (hasHighWatermark ? 1 : 0));

        if (hasReplicaDirectoryId)
        {
            writer.WriteUnsignedVarInt(0);
            writer.WriteUnsignedVarInt(16);
            writer.WriteUuid(ReplicaDirectoryId);
        }

        if (hasHighWatermark)
        {
            writer.WriteUnsignedVarInt(1);
            writer.WriteUnsignedVarInt(sizeof(long));
            writer.WriteInt64(HighWatermark);
        }
    }
}

/// <summary>
/// Topic to forget in a fetch session.
/// </summary>
public sealed class ForgottenTopic
{
    /// <summary>
    /// Topic name (v7-v12).
    /// </summary>
    public string? Topic
    {
        get; init;
    }

    /// <summary>
    /// Topic ID (v13+).
    /// Callers must populate this from ClusterMetadata when fetch session support is added.
    /// The UUID must match the one used in FetchRequestTopic.TopicId, or the broker
    /// returns UNKNOWN_TOPIC_ID (error 100) for the forgotten partition.
    /// </summary>
    public Guid TopicId
    {
        get; init;
    }

    /// <summary>
    /// Partitions to forget.
    /// </summary>
    public required IReadOnlyList<int> Partitions
    {
        get; init;
    }

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        if (version >= 13)
        {
            writer.WriteUuid(TopicId);
        }
        else
        {
            if (FetchRequest.IsFlexibleVersion(version))
            {
                writer.WriteCompactString(Topic);
            }
            else
            {
                writer.WriteString(Topic);
            }
        }

        if (FetchRequest.IsFlexibleVersion(version))
        {
            writer.WriteCompactArray(
                Partitions,
                static (ref KafkaProtocolWriter w, int p) => w.WriteInt32(p));
        }
        else
        {
            writer.WriteArray(
                Partitions,
                static (ref KafkaProtocolWriter w, int p) => w.WriteInt32(p));
        }

        if (FetchRequest.IsFlexibleVersion(version))
        {
            writer.WriteEmptyTaggedFields();
        }
    }
}

/// <summary>
/// Replica state for follower fetching (v15+).
/// </summary>
public sealed class ReplicaState
{
    public int ReplicaId
    {
        get; init;
    } = -1;
    public long ReplicaEpoch
    {
        get; init;
    } = -1;

    public void Write(ref KafkaProtocolWriter writer, short version)
    {
        writer.WriteInt32(ReplicaId);
        writer.WriteInt64(ReplicaEpoch);
        writer.WriteEmptyTaggedFields();
    }
}

/// <summary>
/// Isolation level for reading records.
/// </summary>
public enum IsolationLevel : sbyte
{
    /// <summary>
    /// Read all records including uncommitted transactions.
    /// </summary>
    ReadUncommitted = 0,

    /// <summary>
    /// Only read committed records.
    /// </summary>
    ReadCommitted = 1
}
