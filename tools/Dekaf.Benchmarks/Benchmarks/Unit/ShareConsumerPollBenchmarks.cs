using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Exercises production polling with deterministic broker responses and persistent iterators.
/// The optional asynchronous response remains pending until the polling caller suspends, allowing
/// allocation comparisons to expose polling state machines hidden by synchronous parser fixtures.
/// This fixture does not model real broker latency or replace Kafka integration validation.
/// </summary>
[MemoryDiagnoser]
public class ShareConsumerPollBenchmarks
{
    private const string Topic = "share-poll";
    private static readonly Guid s_topicId = Guid.Parse("b69e8b44-c498-4d45-b148-aaea33762965");
    private KafkaShareConsumer<int, int> _compatibility = null!;
    private KafkaShareConsumer<int, int> _borrowed = null!;
    private MetadataManager _metadata = null!;
    private Connection _connection = null!;
    private IAsyncEnumerator<ShareConsumeResult<int, int>> _records = null!;
    private IAsyncEnumerator<ShareConsumeBatch<int, int>> _batches = null!;
    private int _acquiredRecordCount;

    [Params(1, 1024)]
    public int RecordCount
    {
        get; set;
    }

    [Params(1, 16)]
    public int BatchCount
    {
        get; set;
    } = 1;

    [Params(false, true)]
    public bool AsynchronousResponse
    {
        get; set;
    }

    internal int IdleFetchMaxWaitMs
    {
        get; set;
    } = 200;
    internal bool RenewalMode
    {
        get; set;
    }
    internal int ReplayChunkSize
    {
        get; set;
    }
    internal ShareAcquisitionShape AcquisitionShape
    {
        get; set;
    }
    // Adds a partition-level NOT_LEADER_OR_FOLLOWER for an unassigned partition to every response,
    // as a broker's share session reports a partition the consumer no longer fetches from it.
    internal bool StalePartitionError
    {
        get; set;
    }
    // Below the fetched record count, compatibility polls buffer the remainder and drain their
    // acknowledgements with a ShareAcknowledge before each later window.
    internal int CompatibilityMaxPollRecords
    {
        get; set;
    }
    // A cancellable token that is never cancelled, as hosted loops and per-iteration timeouts pass.
    internal CancellationToken PollCancellationToken
    {
        get; set;
    }

    [GlobalSetup]
    public async ValueTask Setup()
    {
        var encodedValue = new ArrayBufferWriter<byte>();
        Serializers.Int32.Serialize(42, ref encodedValue, default);
        var records = new Record[RecordCount];
        for (int index = 0; index < records.Length; index++)
        {
            records[index] = new Record { OffsetDelta = index, IsKeyNull = true, Value = encodedValue.WrittenMemory };
        }

        var bytes = new ArrayBufferWriter<byte>();
        for (int index = 0; index < BatchCount; index++)
        {
            using var batch = new RecordBatch
            {
                BaseOffset = 1000 + index * RecordCount,
                LastOffsetDelta = RecordCount - 1,
                Records = records
            };
            batch.Write(bytes);
        }

        int totalRecords = checked(RecordCount * BatchCount);
        ShareFetchAcquiredRecords[] acquired = ShareAcquisitionFixture.Create(1000, totalRecords, AcquisitionShape);
        long[] offsets = ShareAcquisitionFixture.Offsets(acquired);
        _acquiredRecordCount = offsets.Length;
        var response = new ShareFetchResponse
        {
            ErrorCode = ErrorCode.None,
            Responses = [new ShareFetchResponseTopic
            {
                TopicId = s_topicId,
                Partitions =
                [
                    new ShareFetchResponsePartition
                    {
                        PartitionIndex = 0,
                        CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                        RecordBytes = bytes.WrittenMemory,
                        AcquiredRecords = acquired
                    },
                    .. StalePartitionError
                        ? new[]
                        {
                            new ShareFetchResponsePartition
                            {
                                PartitionIndex = 1,
                                ErrorCode = ErrorCode.NotLeaderOrFollower,
                                CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                                AcquiredRecords = []
                            }
                        }
                        : []
                ]
            }],
            NodeEndpoints = []
        };
        _connection = new Connection(response, AsynchronousResponse);
        var pool = new Pool(_connection);
        _metadata = new MetadataManager(pool, ["localhost:9092"]);
        _connection.MetadataResponse = new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics = [new TopicMetadata
            {
                ErrorCode = ErrorCode.None,
                Name = Topic,
                TopicId = s_topicId,
                Partitions = [new PartitionMetadata
                {
                    ErrorCode = ErrorCode.None,
                    PartitionIndex = 0,
                    LeaderId = 1,
                    ReplicaNodes = [1],
                    IsrNodes = [1]
                }]
            }]
        };
        _metadata.Metadata.Update(_connection.MetadataResponse);
        _compatibility = CreateConsumer(pool, CompatibilityMaxPollRecords);
        _borrowed = CreateConsumer(pool, ReplayChunkSize);
        _records = _compatibility.PollAsync(PollCancellationToken).GetAsyncEnumerator();
        _batches = _borrowed.PollBatchesAsync(PollCancellationToken).GetAsyncEnumerator();
        await ValidatePolling(offsets, acquired);
        long expected = 0;
        foreach (long offset in offsets)
        {
            expected += offset + 42;
        }

        long borrowedChecksum = ReplayChunkSize != 0 ? await PollBorrowedChunkedRenewalCycle()
            : RenewalMode ? await PollBorrowedRenewalCycle() : await PollBorrowedBatch();
        if (await PollCompatibilityBatch() != expected || borrowedChecksum != expected)
        {
            throw new InvalidOperationException("Polling changed the acquired records.");
        }

        if (CompatibilityMaxPollRecords != 0 && CompatibilityMaxPollRecords < _acquiredRecordCount
            && _connection.AcknowledgeRequests == 0)
        {
            throw new InvalidOperationException("Buffered polling must drain acknowledgements with a ShareAcknowledge.");
        }
    }

    [Benchmark]
    public async ValueTask<long> PollCompatibilityBatch()
    {
        long checksum = 0;
        for (int index = 0; index < _acquiredRecordCount; index++)
        {
            ValueTask<bool> next = _records.MoveNextAsync();
            if (!next.IsCompleted)
            {
                _connection.CompletePendingFetch();
            }

            if (!await next)
            {
                throw new InvalidOperationException("Polling ended before the batch was delivered.");
            }

            checksum += _records.Current.Offset + _records.Current.Value;
        }

        return checksum;
    }

    [Benchmark]
    public async ValueTask<long> PollBorrowedBatch()
    {
        long checksum = 0;
        for (int index = 0; index < BatchCount; index++)
        {
            ValueTask<bool> next = _batches.MoveNextAsync();
            if (!next.IsCompleted)
            {
                _connection.CompletePendingFetch();
            }

            if (!await next)
            {
                throw new InvalidOperationException("Batch polling ended before delivery.");
            }

            foreach (ShareBatchRecord<int, int> record in _batches.Current)
            {
                checksum += record.Offset + record.Value;
            }
        }

        return checksum;
    }

    internal async ValueTask<long> PollBorrowedRenewalCycle()
    {
        ValueTask<bool> next = _batches.MoveNextAsync();
        if (!next.IsCompleted)
        {
            _connection.CompletePendingFetch();
        }

        if (!await next)
        {
            throw new InvalidOperationException("Batch polling ended before delivery.");
        }

        long checksum = 0;
        foreach (ShareBatchRecord<int, int> record in _batches.Current)
        {
            checksum += record.Offset + record.Value;
            _batches.Current.Acknowledge(record, AcknowledgeType.Renew);
        }

        await _borrowed.CommitAsync();
        if (!await _batches.MoveNextAsync())
        {
            throw new InvalidOperationException("Renewal replay ended before delivery.");
        }

        int acknowledged = 0;
        foreach (ShareBatchRecord<int, int> record in _batches.Current)
        {
            if (++acknowledged == _acquiredRecordCount)
            {
                break; // Leave the last renewal active while earlier Accepts are pending.
            }

            _batches.Current.Acknowledge(record);
        }

        int commitsBeforeReplay = _connection.AcknowledgeRequests;
        if (!await _batches.MoveNextAsync())
        {
            throw new InvalidOperationException("Unread renewal was lost.");
        }

        if (_connection.AcknowledgeRequests != commitsBeforeReplay + 1)
        {
            throw new InvalidOperationException("Pending replay dispositions were not sent.");
        }

        foreach (ShareBatchRecord<int, int> record in _batches.Current)
        {
            _batches.Current.Acknowledge(record);
        }

        return checksum;
    }

    internal async ValueTask<long> PollBorrowedChunkedRenewalCycle()
    {
        for (int batchIndex = 0; batchIndex < BatchCount; batchIndex++)
        {
            ValueTask<bool> next = _batches.MoveNextAsync();
            if (!next.IsCompleted)
            {
                _connection.CompletePendingFetch();
            }

            if (!await next)
            {
                throw new InvalidOperationException("Batch polling ended before acquisition.");
            }

            foreach (ShareBatchRecord<int, int> record in _batches.Current)
            {
                _batches.Current.Acknowledge(record, AcknowledgeType.Renew);
            }
        }

        await _borrowed.CommitAsync();

        int replayed = 0;
        long checksum = 0;
        while (replayed < _acquiredRecordCount)
        {
            if (!await _batches.MoveNextAsync())
            {
                throw new InvalidOperationException("Renewal replay ended before completion.");
            }

            if (_batches.Current.Count > ReplayChunkSize)
            {
                throw new InvalidOperationException("Renewal replay exceeded its poll budget.");
            }

            foreach (ShareBatchRecord<int, int> record in _batches.Current)
            {
                checksum += record.Offset + record.Value;
                _batches.Current.Acknowledge(record);
                replayed++;
            }
        }

        await _borrowed.CommitAsync();
        if (replayed != _acquiredRecordCount)
        {
            throw new InvalidOperationException("Renewal replay changed acquisition cardinality.");
        }

        return checksum;
    }

    private async ValueTask ValidatePolling(long[] offsets, ShareFetchAcquiredRecords[] acquired)
    {
        int rangeIndex = 0;
        foreach (long offset in offsets)
        {
            while (offset > acquired[rangeIndex].LastOffset)
            {
                rangeIndex++;
            }

            ValueTask<bool> next = _records.MoveNextAsync();
            if (!next.IsCompleted)
            {
                _connection.CompletePendingFetch();
            }

            if (!await next || _records.Current.Offset != offset || _records.Current.Value != 42
                || _records.Current.DeliveryCount != acquired[rangeIndex].DeliveryCount)
            {
                throw new InvalidOperationException("Compatibility polling changed acquisition order or delivery count.");
            }
        }

        int recordIndex = 0;
        rangeIndex = 0;
        for (int batchIndex = 0; batchIndex < BatchCount; batchIndex++)
        {
            ValueTask<bool> next = _batches.MoveNextAsync();
            if (!next.IsCompleted)
            {
                _connection.CompletePendingFetch();
            }

            if (!await next)
            {
                throw new InvalidOperationException("Borrowed polling lost an acquired batch.");
            }

            foreach (ShareBatchRecord<int, int> record in _batches.Current)
            {
                if (recordIndex >= offsets.Length || record.Offset != offsets[recordIndex++])
                {
                    throw new InvalidOperationException("Borrowed polling changed acquisition order.");
                }

                while (record.Offset > acquired[rangeIndex].LastOffset)
                {
                    rangeIndex++;
                }

                if (record.Value != 42 || record.DeliveryCount != acquired[rangeIndex].DeliveryCount)
                {
                    throw new InvalidOperationException("Borrowed polling changed record data or delivery count.");
                }

                if (RenewalMode)
                {
                    _batches.Current.Acknowledge(record);
                }
            }
        }

        if (recordIndex != offsets.Length)
        {
            throw new InvalidOperationException("Borrowed polling changed acquisition cardinality.");
        }
    }

    [GlobalCleanup]
    public async ValueTask Cleanup()
    {
        _metadataRestoreTimer?.Dispose();
        _connection.Asynchronous = false;
        await _records.DisposeAsync();
        await _batches.DisposeAsync();
        await _compatibility.DisposeAsync();
        await _borrowed.DisposeAsync();
        await _metadata.DisposeAsync();
    }

    private static readonly FieldInfo s_pendingReleaseTask = typeof(KafkaShareConsumer<int, int>)
        .GetField("_pendingReleaseTask", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal async ValueTask PrepareUnsubscribeCycles()
    {
        await _batches.DisposeAsync();
        await _borrowed.CommitAsync();
        _connection.CaptureReleases = true;
    }

    internal async ValueTask<long> PollThenUnsubscribe()
    {
        _borrowed.Subscribe(Topic);
        _batches = _borrowed.PollBatchesAsync().GetAsyncEnumerator();
        ValueTask<bool> next = _batches.MoveNextAsync();
        if (!next.IsCompleted)
        {
            _connection.CompletePendingFetch();
        }

        if (!await next)
        {
            throw new InvalidOperationException("No first batch to unsubscribe from.");
        }

        _borrowed.Unsubscribe();
        if (s_pendingReleaseTask.GetValue(_borrowed) is Task pending)
        {
            await pending;
        }

        await _batches.DisposeAsync();
        PublishJoinedMembership(_borrowed);
        return _connection.ReleasedOffsets;
    }

    private Action<ShareGroupHeartbeatAssignment>? _publishIdleAssignment;
    private Func<ValueTask<bool>>? _idleMoveNext;
    private static readonly ShareGroupHeartbeatAssignment s_emptyAssignment = new() { TopicPartitions = [] };
    private static readonly ShareGroupHeartbeatAssignment s_assignedPartition = new()
    {
        TopicPartitions = [new ShareGroupHeartbeatTopicPartitions { TopicId = s_topicId, Partitions = [0] }]
    };

    private Func<int, CancellationToken, ValueTask>? _sendHeartbeat;
    private Func<int, CancellationToken, ValueTask<bool>>? _sendLegacyHeartbeat;

    internal void PrepareSubscriptionHeartbeats()
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object coordinator = typeof(KafkaShareConsumer<int, int>).GetField("_coordinator", Flags)!.GetValue(_compatibility)!;
        typeof(ShareConsumerCoordinator).GetField("_coordinatorId", Flags)!.SetValue(coordinator, 1);
        MethodInfo method = typeof(ShareConsumerCoordinator).GetMethod("SendShareGroupHeartbeatAsync", Flags)!;
        // Keep the same fixture compatible with the baseline, whose heartbeat reports whether it
        // carried an assignment.
        if (method.ReturnType == typeof(ValueTask))
        {
            _sendHeartbeat = method.CreateDelegate<Func<int, CancellationToken, ValueTask>>(coordinator);
        }
        else
        {
            _sendLegacyHeartbeat = method.CreateDelegate<Func<int, CancellationToken, ValueTask<bool>>>(coordinator);
        }
    }

    // Both signatures go through the same pooled state machine, so the baseline and the candidate
    // pay the same wrapper cost and neither allocates when the response completes asynchronously.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask SendSubscriptionHeartbeat()
    {
        if (_sendHeartbeat is { } send)
        {
            ValueTask pending = send(1, CancellationToken.None);
            _connection.CompleteHeartbeat();
            await pending;
        }
        else
        {
            ValueTask<bool> pending = _sendLegacyHeartbeat!(1, CancellationToken.None);
            _connection.CompleteHeartbeat();
            await pending;
        }
    }

    internal void RepeatSubscription(bool batch)
    {
        (batch ? _borrowed : _compatibility).Subscribe(Topic);
    }

    internal void PrepareIdlePolling(bool batch)
    {
        KafkaShareConsumer<int, int> consumer = batch ? _borrowed : _compatibility;
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object coordinator = typeof(KafkaShareConsumer<int, int>).GetField("_coordinator", Flags)!.GetValue(consumer)!;
        _publishIdleAssignment = typeof(ShareConsumerCoordinator)
            .GetMethod("ProcessShareGroupAssignment", Flags)!
            .CreateDelegate<Action<ShareGroupHeartbeatAssignment>>(coordinator);
        _idleMoveNext = batch ? _batches.MoveNextAsync : _records.MoveNextAsync;
        PublishEmptyAssignment();
    }

    internal ValueTask<bool> BeginIdleRound()
    {
        PublishEmptyAssignment();
        return _idleMoveNext!();
    }

    internal void PublishIdleAssignment()
    {
        _publishIdleAssignment!(s_assignedPartition);
    }
    internal void PublishEmptyAssignment()
    {
        _publishIdleAssignment!(s_emptyAssignment);
    }
    private MetadataResponse? _missingLeader;
    private Timer? _metadataRestoreTimer;
    private TaskCompletionSource<bool>? _metadataRestored;
    private bool _asynchronousMetadata;
    private MissingLeaderAssignment? _missingLeaderAssignment;

    internal void PrepareMissingLeaderPolling(bool batch, bool asynchronousMetadata = false)
    {
        _asynchronousMetadata = asynchronousMetadata;
        PrepareIdlePolling(batch);
        PublishIdleAssignment();
        _missingLeader = new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics = [new TopicMetadata
            {
                ErrorCode = ErrorCode.None,
                Name = Topic,
                TopicId = s_topicId,
                Partitions = [new PartitionMetadata
                {
                    ErrorCode = ErrorCode.None,
                    PartitionIndex = 0,
                    LeaderId = -1,
                    ReplicaNodes = [1],
                    IsrNodes = [1]
                }]
            }]
        };
        _metadataRestoreTimer = new Timer(static state =>
        {
            var self = (ShareConsumerPollBenchmarks)state!;
            try
            {
                self._metadata.Metadata.Update(self._connection.MetadataResponse);
                self._connection.PendingMetadata?.TrySetResult(self._connection.MetadataResponse);
                self._metadataRestored!.TrySetResult(true);
            }
            catch (Exception error)
            {
                self._connection.PendingMetadata?.TrySetException(error);
                self._metadataRestored!.TrySetException(error);
            }
        }, this, Timeout.Infinite, Timeout.Infinite);
        // The first assignment enumeration in these warmed polls is broker routing.
        // Arm restoration only after routing has inspected the unavailable leader.
        // Unlike arming after MoveNextAsync returns, this also lets the old synchronous
        // spin finish. Subsequent enumerations use the ordinary HashSet enumerator.
        _missingLeaderAssignment = new MissingLeaderAssignment(this) { new(Topic, 0) };
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        KafkaShareConsumer<int, int> consumer = batch ? _borrowed : _compatibility;
        object coordinator = typeof(KafkaShareConsumer<int, int>).GetField("_coordinator", Flags)!.GetValue(consumer)!;
        typeof(ShareConsumerCoordinator).GetField("_assignedPartitions", Flags)!
            .SetValue(coordinator, _missingLeaderAssignment);
    }

    internal async ValueTask<bool> PollWithMissingLeader(int metadataDelayMs)
    {
        _metadata.Metadata.Update(_missingLeader!);
        var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _metadataRestored = restored;
        if (_asynchronousMetadata)
        {
            _connection.PendingMetadata = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _missingLeaderAssignment!.Prepare(metadataDelayMs);
        try
        {
            bool delivered = await _idleMoveNext!();
            if (!_missingLeaderAssignment.ObservedMissingLeader)
            {
                throw new InvalidOperationException("Polling did not inspect the missing leader.");
            }

            return delivered;
        }
        finally
        {
            // Join the fixture's independent metadata publication before the next
            // operation, including when the client already refreshed it itself.
            try
            {
                if (_missingLeaderAssignment.ObservedMissingLeader)
                {
                    await restored.Task;
                }
            }
            finally
            {
                _metadataRestored = null;
                _connection.PendingMetadata = null;
            }
        }
    }

    private sealed class MissingLeaderAssignment(ShareConsumerPollBenchmarks poll)
        : HashSet<TopicPartition>, IEnumerable<TopicPartition>
    {
        private int _delayMs;
        internal bool ObservedMissingLeader
        {
            get; private set;
        }

        internal void Prepare(int delayMs)
        {
            _delayMs = delayMs;
            ObservedMissingLeader = false;
        }

        IEnumerator<TopicPartition> IEnumerable<TopicPartition>.GetEnumerator()
        {
            return ObservedMissingLeader ? base.GetEnumerator() : ObserveRouting();
        }

        private IEnumerator<TopicPartition> ObserveRouting()
        {
            using HashSet<TopicPartition>.Enumerator partitions = base.GetEnumerator();
            while (partitions.MoveNext())
            {
                yield return partitions.Current;
            }

            if (poll._metadata.Metadata.GetPartitionLeader(Topic, 0) is not null)
            {
                throw new InvalidOperationException("Metadata was restored before missing-leader routing completed.");
            }

            ObservedMissingLeader = true;
            poll._metadataRestoreTimer!.Change(_delayMs, Timeout.Infinite);
        }
    }
    private KafkaShareConsumer<int, int> CreateConsumer(Pool pool, int maxPollRecords = 0)
    {
        var consumer = new KafkaShareConsumer<int, int>(new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-poll-benchmark",
            FetchMaxWaitMs = IdleFetchMaxWaitMs,
            MaxPollRecords = maxPollRecords == 0 ? checked(RecordCount * BatchCount) : maxPollRecords,
            AcknowledgementMode = RenewalMode ? ShareAcknowledgementMode.Explicit : ShareAcknowledgementMode.Implicit
        }, Serializers.Int32, Serializers.Int32, pool, _metadata);
        // Bypass joining a real group only during fixture setup. Fetching, session bookkeeping,
        // inline acknowledgements, parsing, delivery, and iterator cleanup use production code.
        typeof(KafkaShareConsumer<int, int>).GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(consumer, true);
        PublishJoinedMembership(consumer);
        consumer.Subscribe(Topic);
        return consumer;
    }

    // Models a completed join: Unsubscribe leaves the group, and unsubscribe cycles rejoin through
    // this bypass instead of a real coordinator discovery and join.
    private static void PublishJoinedMembership(KafkaShareConsumer<int, int> consumer)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object coordinator = typeof(KafkaShareConsumer<int, int>).GetField("_coordinator", Flags)!.GetValue(consumer)!;
        typeof(ShareConsumerCoordinator).GetField("_memberId", Flags)!.SetValue(coordinator, "member-1");
        typeof(ShareConsumerCoordinator).GetField("_coordinatorId", Flags)!.SetValue(coordinator, 1);
        // Absent before Unsubscribe left the group; the gate also runs this source on that baseline.
        typeof(ShareConsumerCoordinator).GetField("_leftGroup", Flags)?.SetValue(coordinator, false);
        typeof(ShareConsumerCoordinator).GetField("_state", Flags)!.SetValue(coordinator, CoordinatorState.Stable);
        typeof(ShareConsumerCoordinator).GetField("_assignedPartitions", Flags)!
            .SetValue(coordinator, new HashSet<TopicPartition> { new(Topic, 0) });
    }

    private sealed class Connection(ShareFetchResponse fetch, bool asynchronous)
        : IKafkaConnection, IKafkaCapabilityProvider, IValueTaskSource<ShareFetchResponse>, IValueTaskSource<ShareGroupHeartbeatResponse>
    {
        private ManualResetValueTaskSourceCore<ShareFetchResponse> _completion;
        private bool _pending;
        private ManualResetValueTaskSourceCore<ShareGroupHeartbeatResponse> _heartbeatCompletion;
        private bool _heartbeatPending;
        private readonly ShareGroupHeartbeatResponse _heartbeat = new() { ErrorCode = ErrorCode.None, MemberEpoch = 1 };
        internal MetadataResponse MetadataResponse
        {
            get; set;
        } = null!;
        internal TaskCompletionSource<MetadataResponse>? PendingMetadata
        {
            get; set;
        }
        internal bool Asynchronous
        {
            get; set;
        } = asynchronous;
        internal int AcknowledgeRequests
        {
            get; private set;
        }
        internal long ReleasedOffsets
        {
            get; private set;
        }
        internal bool CaptureReleases
        {
            get; set;
        }
        private readonly ShareAcknowledgeResponse _acknowledge = new()
        {
            ErrorCode = ErrorCode.None,
            Responses = [],
            NodeEndpoints = []
        };
        public int BrokerId => 1;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;
        public KafkaConnectionCapabilities Capabilities
        {
            get;
        } = KafkaConnectionCapabilities.Create(new ApiVersionsResponse
        {
            ErrorCode = ErrorCode.None,
            ApiKeys = [new ApiVersion(ApiKey.ShareGroupHeartbeat, 0, 1), new ApiVersion(ApiKey.ShareFetch, 1, 2), new ApiVersion(ApiKey.ShareAcknowledge, 1, 2),
                new ApiVersion(ApiKey.Metadata, MetadataRequest.LowestSupportedVersion, MetadataRequest.HighestSupportedVersion)]
        });

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            if (request is MetadataRequest && PendingMetadata is { } metadata)
            {
                return AwaitMetadataAsync<TResponse>(metadata.Task, token);
            }

            if (request is ShareAcknowledgeRequest acknowledge)
            {
                AcknowledgeRequests++;
                if (CaptureReleases)
                {
                    if (acknowledge.ShareSessionEpoch != ShareSessionManager.CloseEpoch)
                    {
                        throw new InvalidOperationException("Unsubscribe did not close the broker session.");
                    }

                    ReleasedOffsets = 0;
                    foreach (ShareAcknowledgeTopic topic in acknowledge.Topics)
                    {
                        foreach (ShareAcknowledgePartition partition in topic.Partitions)
                        {
                            foreach (ShareAcknowledgeBatch batch in partition.AcknowledgementBatches!)
                            {
                                foreach (byte type in batch.AcknowledgeTypes)
                                {
                                    if (type != (byte)AcknowledgeType.Release)
                                    {
                                        throw new InvalidOperationException("Unsubscribe sent a non-release disposition.");
                                    }
                                }
                            }
                        }
                    }
                    // Model the broker's final-session release, including unparsed records.
                    foreach (ShareFetchResponseTopic topic in fetch.Responses)
                    {
                        foreach (ShareFetchResponsePartition partition in topic.Partitions)
                        {
                            foreach (ShareFetchAcquiredRecords acquired in partition.AcquiredRecords)
                            {
                                ReleasedOffsets += acquired.LastOffset - acquired.FirstOffset + 1;
                            }
                        }
                    }
                }
            }

            if (Asynchronous && request is ShareGroupHeartbeatRequest)
            {
                if (_heartbeatPending)
                {
                    throw new InvalidOperationException("The fixture allows one pending heartbeat at a time.");
                }

                _heartbeatCompletion.Reset();
                _heartbeatPending = true;
                return new ValueTask<TResponse>((IValueTaskSource<TResponse>)(object)this, _heartbeatCompletion.Version);
            }

            if (Asynchronous && request is ShareFetchRequest)
            {
                if (_pending)
                {
                    throw new InvalidOperationException("The fixture allows one pending fetch at a time.");
                }

                _completion.Reset();
                _pending = true;
                return new ValueTask<TResponse>((IValueTaskSource<TResponse>)(object)this, _completion.Version);
            }

            IKafkaResponse response = request switch
            {
                ShareGroupHeartbeatRequest => _heartbeat,
                ShareFetchRequest => fetch,
                ShareAcknowledgeRequest => _acknowledge,
                MetadataRequest => MetadataResponse,
                _ => throw new NotSupportedException(typeof(TRequest).Name)
            };
            return ValueTask.FromResult((TResponse)response);
        }

        private static async ValueTask<TResponse> AwaitMetadataAsync<TResponse>(
            Task<MetadataResponse> pending, CancellationToken token)
            where TResponse : IKafkaResponse
        {
            return (TResponse)(IKafkaResponse)await pending.WaitAsync(token);
        }

        internal void CompletePendingFetch()
        {
            if (!_pending)
            {
                throw new InvalidOperationException("Polling suspended without a pending fixture response.");
            }

            _pending = false;
            _completion.SetResult(fetch);
        }

        internal void CompleteHeartbeat()
        {
            if (!_heartbeatPending)
            {
                return;
            }

            _heartbeatPending = false;
            _heartbeatCompletion.SetResult(_heartbeat);
        }

        ShareGroupHeartbeatResponse IValueTaskSource<ShareGroupHeartbeatResponse>.GetResult(short token)
        {
            return _heartbeatCompletion.GetResult(token);
        }
        ValueTaskSourceStatus IValueTaskSource<ShareGroupHeartbeatResponse>.GetStatus(short token)
        {
            return _heartbeatCompletion.GetStatus(token);
        }
        void IValueTaskSource<ShareGroupHeartbeatResponse>.OnCompleted(Action<object?> continuation, object? state,
            short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _heartbeatCompletion.OnCompleted(continuation, state, token, flags);
        }

        ShareFetchResponse IValueTaskSource<ShareFetchResponse>.GetResult(short token)
        {
            return _completion.GetResult(token);
        }
        ValueTaskSourceStatus IValueTaskSource<ShareFetchResponse>.GetStatus(short token)
        {
            return _completion.GetStatus(token);
        }
        void IValueTaskSource<ShareFetchResponse>.OnCompleted(Action<object?> continuation, object? state,
            short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _completion.OnCompleted(continuation, state, token, flags);
        }
        public ValueTask ConnectAsync(CancellationToken token = default)
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
    }

    private sealed class Pool(IKafkaConnection connection) : IConnectionPool
    {
        public ValueTask<IKafkaConnection> GetConnectionAsync(int brokerId, CancellationToken token = default)
        {
            return ValueTask.FromResult(connection);
        }
        public ValueTask<IKafkaConnection> GetConnectionAsync(string host, int port, CancellationToken token = default)
        {
            return ValueTask.FromResult(connection);
        }
        public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(int brokerId, int index, CancellationToken token = default)
        {
            return ValueTask.FromResult(connection);
        }
        public void RegisterBroker(int id, string host, int port)
        {
        }
        public ValueTask<int> ScaleConnectionGroupAsync(int id, int count, CancellationToken token = default)
        {
            return ValueTask.FromResult(1);
        }
        public ValueTask<IKafkaConnection?> ShrinkConnectionGroupAsync(int id, int count, CancellationToken token = default)
        {
            return ValueTask.FromResult<IKafkaConnection?>(null);
        }
        public ValueTask RemoveConnectionAsync(int id)
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask CloseAllAsync()
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
