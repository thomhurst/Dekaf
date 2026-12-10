using Dekaf.Compression;
using Dekaf.Diagnostics;
using Dekaf.Producer;
using Dekaf.Protocol.Records;

namespace Dekaf.Protocol.Messages;

/// <summary>
/// Fetch response (API key 1).
/// Contains records fetched from topic partitions.
/// </summary>
public sealed class FetchResponse : IKafkaResponse
{
    internal const int MaxNodeEndpointCount = ProduceResponse.MaxNodeEndpointCount;

    // Pool to reuse FetchResponse instances across fetch cycles.
    // One instance per fetch cycle, so a small pool suffices.
    private static readonly FetchResponsePool s_pool = new();

    // Pools for the lists used as backing storage for Responses.
    // Avoids allocating new List/array per fetch cycle.
    private static readonly FetchResponseTopicListPool s_topicListPool = new();

    private int _pooled; // 0 = active, 1 = returned to pool; used with Interlocked for atomic guard
    private IReadOnlyList<FetchResponseTopic> _responses = Array.Empty<FetchResponseTopic>();

    public static ApiKey ApiKey => ApiKey.Fetch;
    public static short LowestSupportedVersion => 4;
    public static short HighestSupportedVersion => 18;

    /// <summary>
    /// Throttle time in milliseconds.
    /// </summary>
    public int ThrottleTimeMs
    {
        get; internal set;
    }

    /// <summary>
    /// Top-level error code.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; internal set;
    }

    /// <summary>
    /// Fetch session ID.
    /// </summary>
    public int SessionId
    {
        get; internal set;
    }

    /// <summary>
    /// Endpoints for current leaders reported in KIP-951 response tagged fields.
    /// </summary>
    public NodeEndpoint[] NodeEndpoints
    {
        get; internal set;
    } = [];

    /// <summary>
    /// Responses per topic.
    /// </summary>
    public IReadOnlyList<FetchResponseTopic> Responses
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _pooled) != 0, this);
            return _responses;
        }
        internal set
        {
            _responses = value;
        }
    }

    /// <summary>
    /// Internal: Pooled memory owner for zero-copy parsing.
    /// Set by KafkaConnection after parsing when records reference the network buffer.
    /// Must be disposed after all records have been consumed.
    /// </summary>
    internal IPooledMemory? PooledMemoryOwner
    {
        get; set;
    }

    /// <summary>
    /// Returns this FetchResponse and all nested topic/partition objects to their pools.
    /// Call after all data has been extracted from the response.
    /// </summary>
    internal void ReturnToPool()
    {
        if (Interlocked.CompareExchange(ref _pooled, 1, 0) != 0)
        {
            return;
        }

        for (int i = 0; i < _responses.Count; i++)
        {
            _responses[i].ReturnToPool();
        }

        // Return the topic list to the pool if it's a pooled list
        if (_responses is List<FetchResponseTopic> topicList)
        {
            s_topicListPool.Return(topicList);
        }

        s_pool.Return(this);
    }

    internal static FetchResponse Rent()
    {
        FetchResponse item = s_pool.Rent();
        Volatile.Write(ref item._pooled, 0);
        return item;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();
        ErrorCode errorCode = version >= 7 ? (ErrorCode)reader.ReadInt16() : ErrorCode.None;
        int sessionId = version >= 7 ? reader.ReadInt32() : 0;

        // Use pooled list to avoid per-fetch array allocation
        List<FetchResponseTopic> responses = s_topicListPool.Rent();
        try
        {
            if (FetchRequest.IsFlexibleVersion(version))
            {
                reader.ReadCompactArrayInto(
                    responses,
                    static (ref KafkaProtocolReader r, short v) => FetchResponseTopic.Read(ref r, v),
                    version);
            }
            else
            {
                reader.ReadArrayInto(
                    responses,
                    static (ref KafkaProtocolReader r, short v) => FetchResponseTopic.Read(ref r, v),
                    version);
            }

            NodeEndpoint[] nodeEndpoints = FetchRequest.IsFlexibleVersion(version)
                ? ReadResponseTaggedFields(ref reader, version)
                : [];

            FetchResponse response = Rent();
            response.ThrottleTimeMs = throttleTimeMs;
            response.ErrorCode = errorCode;
            response.SessionId = sessionId;
            response.Responses = responses;
            response.NodeEndpoints = nodeEndpoints;
            return response;
        }
        catch
        {
            for (int i = 0; i < responses.Count; i++)
            {
                responses[i].ReturnToPoolAfterFailedParse();
            }

            s_topicListPool.Return(responses);
            throw;
        }
    }

    private static NodeEndpoint[] ReadResponseTaggedFields(ref KafkaProtocolReader reader, short version)
    {
        NodeEndpoint[]? nodeEndpoints = null;
        int numFields = reader.ReadUnsignedVarInt();
        for (int i = 0; i < numFields; i++)
        {
            int tag = reader.ReadUnsignedVarInt();
            int size = reader.ReadUnsignedVarInt();
            long start = reader.Consumed;

            if (tag == 0 && version >= 16)
            {
                nodeEndpoints = reader.ReadCompactArray(
                    static (ref KafkaProtocolReader r) => NodeEndpoint.Read(ref r),
                    minElementSize: 11,
                    maxCount: MaxNodeEndpointCount);
            }
            else
            {
                reader.Skip(size);
            }

            LeaderDiscoveryFields.SkipRemaining(ref reader, start, size);
        }

        return nodeEndpoints ?? [];
    }

    private sealed class FetchResponsePool() : ObjectPool<FetchResponse>(maxPoolSize: 16)
    {
        protected override FetchResponse Create()
        {
            return new();
        }

        protected override void Reset(FetchResponse item)
        {
            item.ThrottleTimeMs = 0;
            item.ErrorCode = ErrorCode.None;
            item.SessionId = 0;
            item.NodeEndpoints = [];
            item._responses = Array.Empty<FetchResponseTopic>();
            item.PooledMemoryOwner = null;
        }
    }

    private sealed class FetchResponseTopicListPool() : ObjectPool<List<FetchResponseTopic>>(maxPoolSize: 32)
    {
        protected override List<FetchResponseTopic> Create()
        {
            return [];
        }

        protected override void Reset(List<FetchResponseTopic> item)
        {
            item.Clear();
        }
    }
}

/// <summary>
/// Topic response in a fetch response.
/// </summary>
public sealed class FetchResponseTopic
{
    // Pool to reuse FetchResponseTopic instances. Typically 1-3 per fetch cycle.
    private static readonly FetchResponseTopicPool s_pool = new();

    // Pool for the partition lists to avoid per-topic-per-fetch array allocation.
    private static readonly FetchResponsePartitionListPool s_partitionListPool = new();

    private int _pooled; // 0 = active, 1 = returned to pool
    private IReadOnlyList<FetchResponsePartition> _partitions = Array.Empty<FetchResponsePartition>();

    /// <summary>
    /// Topic name (v0-v12).
    /// </summary>
    public string? Topic
    {
        get; internal set;
    }

    /// <summary>
    /// Topic ID (v13+).
    /// </summary>
    public Guid TopicId
    {
        get; internal set;
    }

    /// <summary>
    /// Partition responses.
    /// </summary>
    public IReadOnlyList<FetchResponsePartition> Partitions
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _pooled) != 0, this);
            return _partitions;
        }
        internal set
        {
            _partitions = value;
        }
    }

    /// <summary>
    /// Returns this FetchResponseTopic and all nested partition objects to their pools.
    /// </summary>
    internal void ReturnToPool()
    {
        if (Interlocked.CompareExchange(ref _pooled, 1, 0) != 0)
        {
            return;
        }

        for (int i = 0; i < _partitions.Count; i++)
        {
            _partitions[i].ReturnToPool();
        }

        // Return the partition list to the pool if it's a pooled list
        if (_partitions is List<FetchResponsePartition> partitionList)
        {
            s_partitionListPool.Return(partitionList);
        }

        s_pool.Return(this);
    }

    internal static FetchResponseTopic Rent()
    {
        FetchResponseTopic item = s_pool.Rent();
        Volatile.Write(ref item._pooled, 0);
        return item;
    }

    internal void ReturnToPoolAfterFailedParse()
    {
        for (int i = 0; i < _partitions.Count; i++)
        {
            _partitions[i].ReturnToPoolAfterFailedParse();
        }

        if (_partitions is List<FetchResponsePartition> partitionList)
        {
            s_partitionListPool.Return(partitionList);
            _partitions = Array.Empty<FetchResponsePartition>();
        }

        ReturnToPool();
    }

    public static FetchResponseTopic Read(ref KafkaProtocolReader reader, short version)
    {
        Guid topicId = Guid.Empty;
        string? topic = null;

        if (version >= 13)
        {
            topicId = reader.ReadUuid();
        }
        else
        {
            // Intern topic names to reuse string instances across fetch cycles.
            topic = FetchRequest.IsFlexibleVersion(version)
                ? TopicNameInternCache.ReadCompact(ref reader)
                : TopicNameInternCache.Read(ref reader);
        }

        // Use pooled list to avoid per-topic array allocation
        List<FetchResponsePartition> partitions = s_partitionListPool.Rent();
        try
        {
            if (FetchRequest.IsFlexibleVersion(version))
            {
                reader.ReadCompactArrayInto(
                    partitions,
                    static (ref KafkaProtocolReader r, short v) => FetchResponsePartition.Read(ref r, v),
                    version);
            }
            else
            {
                reader.ReadArrayInto(
                    partitions,
                    static (ref KafkaProtocolReader r, short v) => FetchResponsePartition.Read(ref r, v),
                    version);
            }

            if (FetchRequest.IsFlexibleVersion(version))
            {
                reader.SkipTaggedFields();
            }

            FetchResponseTopic result = Rent();
            result.Topic = topic;
            result.TopicId = topicId;
            result.Partitions = partitions;
            return result;
        }
        catch
        {
            for (int i = 0; i < partitions.Count; i++)
            {
                partitions[i].ReturnToPoolAfterFailedParse();
            }

            s_partitionListPool.Return(partitions);
            throw;
        }
    }

    private sealed class FetchResponseTopicPool() : ObjectPool<FetchResponseTopic>(maxPoolSize: 32)
    {
        protected override FetchResponseTopic Create()
        {
            return new();
        }

        protected override void Reset(FetchResponseTopic item)
        {
            item.Topic = null;
            item.TopicId = Guid.Empty;
            item._partitions = Array.Empty<FetchResponsePartition>();
        }
    }

    private sealed class FetchResponsePartitionListPool() : ObjectPool<List<FetchResponsePartition>>(maxPoolSize: 64)
    {
        protected override List<FetchResponsePartition> Create()
        {
            return [];
        }

        protected override void Reset(List<FetchResponsePartition> item)
        {
            item.Clear();
        }
    }
}

/// <summary>
/// Partition response in a fetch response.
/// </summary>
public sealed class FetchResponsePartition
{
    // Pool for reusing List<RecordBatch> instances to reduce GC pressure.
    private static readonly RecordBatchListPool s_recordBatchListPool = new();

    // Pool for reusing List<AbortedTransaction> instances to avoid per-partition array allocation.
    private static readonly AbortedTransactionListPool s_abortedTxListPool = new();

    // Pool to reuse FetchResponsePartition instances. Typically 1-6+ per fetch cycle.
    private static readonly FetchResponsePartitionPool s_pool = new();

    private int _pooled; // 0 = active, 1 = returned to pool
    private IReadOnlyList<RecordBatch>? _records;
    private IReadOnlyList<AbortedTransaction>? _abortedTransactions;

    internal static List<RecordBatch> RentRecordBatchList()
    {
        return s_recordBatchListPool.Rent();
    }

    internal static void ReturnRecordBatchList(List<RecordBatch> list)
    {
        s_recordBatchListPool.Return(list);
    }

    internal static void ReturnRecordBatchListAfterFailedParse(List<RecordBatch>? list)
    {
        if (list is null)
        {
            return;
        }

        for (int i = 0; i < list.Count; i++)
        {
            list[i].DisposeAndReturnUnownedConsumerBatch();
        }

        s_recordBatchListPool.Return(list);
    }

    /// <summary>
    /// Partition index.
    /// </summary>
    public int PartitionIndex
    {
        get; internal set;
    }

    /// <summary>
    /// Error code.
    /// </summary>
    public ErrorCode ErrorCode
    {
        get; internal set;
    }

    /// <summary>
    /// High watermark.
    /// </summary>
    public long HighWatermark
    {
        get; internal set;
    }

    /// <summary>
    /// Last stable offset (for transactions).
    /// </summary>
    public long LastStableOffset
    {
        get; internal set;
    } = -1;

    /// <summary>
    /// Log start offset.
    /// </summary>
    public long LogStartOffset
    {
        get; internal set;
    } = -1;

    /// <summary>
    /// Diverging epoch (v12+).
    /// </summary>
    public EpochEndOffset? DivergingEpoch
    {
        get; internal set;
    }

    /// <summary>
    /// Current leader (v12+).
    /// </summary>
    public LeaderIdAndEpoch? CurrentLeader
    {
        get; internal set;
    }

    /// <summary>
    /// Snapshot ID (v12+).
    /// </summary>
    public SnapshotId? SnapshotId
    {
        get; internal set;
    }

    /// <summary>
    /// Aborted transactions (for read committed isolation).
    /// </summary>
    public IReadOnlyList<AbortedTransaction>? AbortedTransactions
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _pooled) != 0, this);
            return _abortedTransactions;
        }
        internal set
        {
            _abortedTransactions = value;
        }
    }

    /// <summary>
    /// Preferred read replica.
    /// </summary>
    public int PreferredReadReplica
    {
        get; internal set;
    } = -1;

    /// <summary>
    /// A <see cref="MalformedProtocolDataException"/> for unreadable record data, a
    /// <see cref="CompressionCodecNotRegisteredException"/> when the batch uses a codec that is not registered,
    /// or a <see cref="DecompressedBatchTooLargeException"/> for a batch over the decompression limit. Only the
    /// last keeps <see cref="Records"/>: the whole batches before the oversized one, which the consumer owns.
    /// </summary>
    internal Exception? RecordParseError
    {
        get; private set;
    }

    /// <summary>
    /// The partition's record batches were left unread because decompressed batches earlier in the
    /// response filled the fetch budget. It has data at the fetch position: the consumer fetches it
    /// again rather than treating it as empty (no end of partition, snapshot end or stuck position).
    /// </summary>
    internal bool RecordsDeferred
    {
        get; set;
    }

    /// <summary>
    /// Record batches.
    /// </summary>
    public IReadOnlyList<RecordBatch>? Records
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _pooled) != 0, this);
            return _records;
        }
        internal set
        {
            _records = value;
        }
    }

    /// <summary>
    /// Returns this FetchResponsePartition to the pool. Non-empty Records lists are transferred
    /// to PendingFetchData; empty Records and AbortedTransactions lists remain wrapper-owned.
    /// </summary>
    internal void ReturnToPool()
    {
        if (Interlocked.CompareExchange(ref _pooled, 1, 0) != 0)
        {
            return;
        }

        // Return the aborted transaction list to the pool.
        // AbortedTransactions is consumed during PendingFetchData.Create and not transferred,
        // so it is safe to return the list here.
        if (_abortedTransactions is List<AbortedTransaction> abortedList)
        {
            s_abortedTxListPool.Return(abortedList);
            _abortedTransactions = null;
        }

        // The consumer detaches the Records lists it moves to PendingFetchData. A list still here was
        // not delivered: a stale, unresolved or failed partition. Its batches are disposed with it, so
        // pooled arrays and their fetch-budget charges go back now rather than never.
        if (_records is List<RecordBatch> records)
        {
            if (records.Count == 0)
            {
                s_recordBatchListPool.Return(records);
            }
            else
            {
                ReturnRecordBatchListAfterFailedParse(records);
            }

            _records = null;
        }

        s_pool.Return(this);
    }

    internal void ReturnToPoolAfterFailedParse()
    {
        if (_records is List<RecordBatch> records)
        {
            ReturnRecordBatchListAfterFailedParse(records);
            _records = null;
        }

        ReturnToPool();
    }

    internal static FetchResponsePartition Rent()
    {
        FetchResponsePartition item = s_pool.Rent();
        Volatile.Write(ref item._pooled, 0);
        return item;
    }

    public static FetchResponsePartition Read(ref KafkaProtocolReader reader, short version)
    {
        int partitionIndex = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();
        long highWatermark = reader.ReadInt64();

        long lastStableOffset = version >= 4 ? reader.ReadInt64() : -1;
        long logStartOffset = version >= 5 ? reader.ReadInt64() : -1;

        EpochEndOffset? divergingEpoch = null;
        LeaderIdAndEpoch? currentLeader = null;
        SnapshotId? snapshotId = null;

        // Use pooled list to avoid per-partition array allocation for aborted transactions
        IReadOnlyList<AbortedTransaction>? abortedTransactions = null;
        List<AbortedTransaction> abortedList = s_abortedTxListPool.Rent();
        bool abortedListReturned = false;
        List<RecordBatch>? records = null;
        Exception? recordParseError = null;
        bool recordsDeferred = false;
        AbortedTransactionTracker abortedTracker = default;

        try
        {
            int abortedCount = FetchRequest.IsFlexibleVersion(version)
                ? reader.ReadCompactArrayInto(
                    abortedList,
                    static (ref KafkaProtocolReader r, short v) => AbortedTransaction.Read(ref r, v),
                    version)
                : reader.ReadArrayInto(
                    abortedList,
                    static (ref KafkaProtocolReader r, short v) => AbortedTransaction.Read(ref r, v),
                    version);

            if (abortedCount > 0)
            {
                abortedTransactions = abortedList;
            }
            else
            {
                // No aborted transactions — return the empty list to the pool immediately
                s_abortedTxListPool.Return(abortedList);
                abortedListReturned = true;
            }

            int preferredReadReplica = version >= 11 ? reader.ReadInt32() : -1;

            // Read record batches
            // COMPACT_RECORDS uses COMPACT_NULLABLE_BYTES encoding (length+1, 0 = null)
            int recordsLength = FetchRequest.IsFlexibleVersion(version)
                ? reader.ReadUnsignedVarInt() - 1
                : reader.ReadInt32();

            if (recordsLength > 0)
            {
                long recordsEndPosition = reader.Consumed + recordsLength;
                abortedTracker = AbortedTransactionTracker.Create(abortedTransactions);

                // A batch of this response filled the fetch budget with decompressed data: leave this
                // partition's batches for a later fetch, from the position the consumer reaches. No batch
                // list, unlike a response whose bytes held no complete batch, so this is not a stuck
                // partition. The skip below moves past the bytes.
                if (!ResponseParsingContext.DecompressedBudgetExhausted)
                {
                    records = RentRecordBatchList();
                }
                else
                {
                    recordsDeferred = true;
                }

                while (records is not null && reader.Consumed < recordsEndPosition && !reader.End)
                {
                    if (ResponseParsingContext.DecompressedBudgetExhausted)
                    {
                        // The batches parsed so far stay; the consumer refetches from after them.
                        break;
                    }

                    try
                    {
                        int availableBytes = (int)(recordsEndPosition - reader.Consumed);
                        records.Add(RecordBatch.Read(ref reader, availableBytes, ref abortedTracker));
                    }
                    catch (InsufficientDataException)
                    {
                        // Partial batch at end of records section — not enough data to read a complete batch.
                        // This is a normal Kafka scenario when the fetch response is truncated.
                        break;
                    }
                    catch (DecompressedBatchTooLargeException ex)
                    {
                        // Not malformed data, so not in the parse-error metric. The batches before it
                        // are whole and readable: they stay, and the consumer delivers them before the
                        // error, so the error comes at the oversized batch's own offset.
                        recordParseError = ex;
                        if (records.Count == 0)
                        {
                            ReturnRecordBatchListAfterFailedParse(records);
                            records = null;
                        }

                        break;
                    }
                    catch (CompressionCodecNotRegisteredException ex)
                    {
                        // A configuration problem, not malformed data: keep it out of the parse-error metric.
                        recordParseError = ex;
                        ReturnRecordBatchListAfterFailedParse(records);
                        records = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        DekafMetrics.BatchParseErrors.Add(1);
                        recordParseError = new MalformedProtocolDataException(
                            $"Failed to parse record batch for partition {partitionIndex}", ex);
                        ReturnRecordBatchListAfterFailedParse(records);
                        records = null;
                        break;
                    }
                }

                // Skip any remaining bytes
                int remaining = (int)(recordsEndPosition - reader.Consumed);
                if (remaining > 0)
                {
                    reader.Skip(remaining);
                }
            }

            if (FetchRequest.IsFlexibleVersion(version))
            {
                ReadPartitionTaggedFields(ref reader, version, out divergingEpoch, out currentLeader, out snapshotId);
            }

            FetchResponsePartition result = Rent();
            result.PartitionIndex = partitionIndex;
            result.ErrorCode = errorCode;
            result.HighWatermark = highWatermark;
            result.LastStableOffset = lastStableOffset;
            result.LogStartOffset = logStartOffset;
            result.DivergingEpoch = divergingEpoch;
            result.CurrentLeader = currentLeader;
            result.SnapshotId = snapshotId;
            result.AbortedTransactions = abortedTransactions;
            result.PreferredReadReplica = preferredReadReplica;
            result.Records = records;
            result.RecordParseError = recordParseError;
            result.RecordsDeferred = recordsDeferred;
            return result;
        }
        catch
        {
            if (!abortedListReturned)
            {
                s_abortedTxListPool.Return(abortedList);
            }

            ReturnRecordBatchListAfterFailedParse(records);
            throw;
        }
        finally
        {
            abortedTracker.Dispose();
        }
    }

    private static void ReadPartitionTaggedFields(
        ref KafkaProtocolReader reader,
        short version,
        out EpochEndOffset? divergingEpoch,
        out LeaderIdAndEpoch? currentLeader,
        out SnapshotId? snapshotId)
    {
        divergingEpoch = null;
        currentLeader = null;
        snapshotId = null;

        int numFields = reader.ReadUnsignedVarInt();
        for (int i = 0; i < numFields; i++)
        {
            int tag = reader.ReadUnsignedVarInt();
            int size = reader.ReadUnsignedVarInt();
            long start = reader.Consumed;

            if (version >= 12)
            {
                switch (tag)
                {
                    case 0:
                        divergingEpoch = LeaderDiscoveryFields.ReadEpochEndOffset(ref reader, size);
                        break;
                    case 1:
                        currentLeader = LeaderDiscoveryFields.ReadLeaderIdAndEpoch(ref reader, size);
                        break;
                    case 2:
                        snapshotId = LeaderDiscoveryFields.ReadSnapshotId(ref reader, size);
                        break;
                    default:
                        reader.Skip(size);
                        break;
                }
            }
            else
            {
                reader.Skip(size);
            }

            LeaderDiscoveryFields.SkipRemaining(ref reader, start, size);
        }
    }

    private sealed class FetchResponsePartitionPool() : ObjectPool<FetchResponsePartition>(maxPoolSize: 64)
    {
        protected override FetchResponsePartition Create()
        {
            return new();
        }

        protected override void Reset(FetchResponsePartition item)
        {
            item.PartitionIndex = 0;
            item.ErrorCode = ErrorCode.None;
            item.HighWatermark = 0;
            item.LastStableOffset = -1;
            item.LogStartOffset = -1;
            item.DivergingEpoch = null;
            item.CurrentLeader = null;
            item.SnapshotId = null;
            item._abortedTransactions = null;
            item.PreferredReadReplica = -1;
            item._records = null;
            item.RecordParseError = null;
            item.RecordsDeferred = false;
        }
    }

    private sealed class RecordBatchListPool() : ObjectPool<List<RecordBatch>>(maxPoolSize: 64)
    {
        protected override List<RecordBatch> Create()
        {
            return [];
        }

        protected override void Reset(List<RecordBatch> item)
        {
            item.Clear();
        }
    }

    private sealed class AbortedTransactionListPool() : ObjectPool<List<AbortedTransaction>>(maxPoolSize: 8)
    {
        protected override List<AbortedTransaction> Create()
        {
            return [];
        }

        protected override void Reset(List<AbortedTransaction> item)
        {
            item.Clear();
        }
    }
}

/// <summary>
/// Aborted transaction information.
/// Struct to avoid per-transaction heap allocation in the consumer hot path.
/// </summary>
public readonly record struct AbortedTransaction
{
    public required long ProducerId
    {
        get; init;
    }
    public required long FirstOffset
    {
        get; init;
    }

    public static AbortedTransaction Read(ref KafkaProtocolReader reader, short version)
    {
        long producerId = reader.ReadInt64();
        long firstOffset = reader.ReadInt64();

        if (FetchRequest.IsFlexibleVersion(version))
        {
            reader.SkipTaggedFields();
        }

        return new AbortedTransaction
        {
            ProducerId = producerId,
            FirstOffset = firstOffset
        };
    }
}

/// <summary>
/// Epoch end offset for diverging epoch.
/// </summary>
public sealed class EpochEndOffset
{
    public int Epoch
    {
        get; init;
    } = -1;
    public long EndOffset
    {
        get; init;
    } = -1;
}

/// <summary>
/// Leader ID and epoch.
/// </summary>
public sealed class LeaderIdAndEpoch
{
    public int LeaderId
    {
        get; init;
    } = -1;
    public int LeaderEpoch
    {
        get; init;
    } = -1;
}

/// <summary>
/// Snapshot ID.
/// </summary>
public sealed class SnapshotId
{
    public long EndOffset
    {
        get; init;
    } = -1;
    public int Epoch
    {
        get; init;
    } = -1;
}
