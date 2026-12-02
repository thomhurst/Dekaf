using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Fetch partition errors without a dedicated recovery path (#3718): non-retriable codes reach the
/// application as that partition's error while the other partitions keep fetching (#4280), and
/// every code backs the partition off and refreshes its metadata instead of refetching it in a
/// tight loop.
/// </summary>
public sealed class ConsumerFetchPartitionErrorTests
{
    private const string Topic = "test-topic";
    private static readonly TopicPartition s_partition0 = new(Topic, 0);
    private static readonly TopicPartition s_partition1 = new(Topic, 1);

    [Test]
    [Arguments(ErrorCode.TopicAuthorizationFailed, true)]
    [Arguments(ErrorCode.ClusterAuthorizationFailed, true)]
    [Arguments(ErrorCode.UnsupportedCompressionType, true)]
    [Arguments(ErrorCode.UnsupportedVersion, true)]
    [Arguments(ErrorCode.UnknownServerError, false)]
    [Arguments(ErrorCode.KafkaStorageError, false)]
    [Arguments(ErrorCode.ReplicaNotAvailable, false)]
    [Arguments(ErrorCode.OffsetNotAvailable, false)]
    [Arguments(ErrorCode.CorruptMessage, false)]
    [Arguments(ErrorCode.LogDirNotFound, false)]
    [Arguments(ErrorCode.BrokerNotAvailable, false)]
    [Arguments(ErrorCode.FetchSessionTopicIdError, false)]
    [Arguments((ErrorCode)32000, false)]
    public async Task IsFatalFetchPartitionError_OnlyListedCodesAreFatal(ErrorCode errorCode, bool expected)
    {
        await Assert.That(KafkaConsumer<string, string>.IsFatalFetchPartitionError(errorCode)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(ErrorCode.TopicAuthorizationFailed)]
    [Arguments(ErrorCode.ClusterAuthorizationFailed)]
    [Arguments(ErrorCode.UnsupportedCompressionType)]
    [Arguments(ErrorCode.UnsupportedVersion)]
    public async Task FatalFetchPartitionError_EndsTheConsumeStream(ErrorCode errorCode)
    {
        var exception = KafkaException.FromErrorCode(errorCode, "fetch failed");

        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(exception)).IsTrue();
    }

    [Test]
    public async Task FetchFromBroker_TopicAuthorizationFailed_QueuesThePartitionsErrorAndKeepsTheOthers()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        List<PendingFetchData>? pendingItems = await InvokeFetchFromBrokerAsync(consumer);
        try
        {
            AuthorizationException? exception = await AssertPartition0ErrorAndPartition1RecordsAsync<AuthorizationException>(pendingItems);
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
            await Assert.That(exception.Message).Contains($"{Topic}-0");
        }
        finally
        {
            DisposeAndReturn(pendingItems);
        }

        // The failed partition backs off instead of failing again at once; the healthy one keeps fetching.
        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task FetchFromBroker_OffsetOutOfRangeWithResetNone_QueuesAnErrorNamingTheFetchPosition()
    {
        using var harness = new Harness(ErrorCode.OffsetOutOfRange);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager, AutoOffsetReset.None);

        List<PendingFetchData>? pendingItems = await InvokeFetchFromBrokerAsync(consumer);
        try
        {
            KafkaException? exception = await AssertPartition0ErrorAndPartition1RecordsAsync<KafkaException>(pendingItems);
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.OffsetOutOfRange);
            await Assert.That(exception.Message)
                .IsEqualTo($"Fetch position 0 is out of range for {Topic}-0 and auto.offset.reset is 'none'");
        }
        finally
        {
            DisposeAndReturn(pendingItems);
        }

        // Nothing to reset to: the position stays for the application to seek from.
        await Assert.That(GetFetchPositions(consumer)[s_partition0]).IsEqualTo(0L);

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task OverlappingResponses_ErrorsCreatedBeforeEitherIsPublished_PublishOne()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // Two responses each carry an error for partition 0 at the same position; the claim
        // is taken at publication, so the second is dropped there.
        int epoch = GetFetchBufferEpoch(consumer);
        await PublishPrefetchedAsync(consumer, CreatePartition0Error(), epoch);
        await PublishPrefetchedAsync(consumer, CreatePartition0Error(), epoch);

        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);
        try
        {
            await Assert.That(buffered.Count(static p => p.TopicPartition == s_partition0 && p.IsError)).IsEqualTo(1);
        }
        finally
        {
            foreach (PendingFetchData pending in buffered)
            {
                pending.Dispose();
            }
        }
    }

    [Test]
    public async Task RecordParseErrors_AreNotDeduplicated()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // A parse error has no backoff: the bounded buffer, not a position claim, throttles its
        // refetches, so every repeat is published.
        int epoch = GetFetchBufferEpoch(consumer);
        await PublishPrefetchedAsync(consumer, CreatePartition0ParseError(), epoch);
        await PublishPrefetchedAsync(consumer, CreatePartition0ParseError(), epoch);

        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);
        try
        {
            await Assert.That(buffered.Count(static p => p.TopicPartition == s_partition0 && p.IsError)).IsEqualTo(2);
        }
        finally
        {
            foreach (PendingFetchData pending in buffered)
            {
                pending.Dispose();
            }
        }
    }

    [Test]
    public async Task DeliveredError_ReleasesOnlyItsOwnPositionClaim()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // An error at position 0 waits while another response advances the fetch position to 5,
        // where a second error claims that position.
        int epoch = GetFetchBufferEpoch(consumer);
        await PublishPrefetchedAsync(consumer, CreatePartition0Error(), epoch);
        GetFetchPositions(consumer)[s_partition0] = 5;
        await PublishPrefetchedAsync(consumer, CreatePartition0Error(), epoch);
        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);
        try
        {
            await Assert.That(buffered.Count).IsEqualTo(2);

            // Delivering the error at 0 must leave the claim at 5 in place. Delivery disposes it.
            PendingFetchData first = buffered[0];
            buffered.RemoveAt(0);
            DeliverQueuedError(consumer, first);
            await PublishPrefetchedAsync(consumer, CreatePartition0Error(), epoch);
            List<PendingFetchData> republished = DrainPrefetchBuffer(consumer);
            buffered.AddRange(republished);
            await Assert.That(republished).IsEmpty();
        }
        finally
        {
            foreach (PendingFetchData pending in buffered)
            {
                pending.Dispose();
            }
        }
    }

    [Test]
    public async Task ErrorForAPositionReplacedBySeek_IsDroppedAndBacksNothingOff()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);
        await AssertBothPartitionsGrouped(consumer);

        // The response was fetched before the seek; its error arrives after it.
        int epochBeforeSeek = GetFetchBufferEpoch(consumer);
        consumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        object? error = typeof(KafkaConsumer<string, string>)
            .GetMethod("CreateFetchPartitionError", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [s_partition0, 1, epochBeforeSeek, KafkaException.FromErrorCode(ErrorCode.TopicAuthorizationFailed, "fetch failed")]);

        await Assert.That(error).IsNull();
        await AssertBothPartitionsGrouped(consumer);
    }

    [Test]
    public async Task ClearDrainingAnUndeliveredError_EndsItsBackoff()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // A current error backs its partition off and waits in the prefetch buffer.
        int epoch = GetFetchBufferEpoch(consumer);
        var error = (PendingFetchData)typeof(KafkaConsumer<string, string>)
            .GetMethod("CreateFetchPartitionError", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [s_partition0, 1, epoch, KafkaException.FromErrorCode(ErrorCode.TopicAuthorizationFailed, "fetch failed")])!;
        await PublishPrefetchedAsync(consumer, error, epoch);
        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);

        // A clear's drain drops it undelivered: the backoff must not outlive it.
        typeof(KafkaConsumer<string, string>)
            .GetMethod("DrainPrefetchBufferForPartitionsCore", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [new HashSet<TopicPartition> { s_partition0 }]);
        await AssertBothPartitionsGrouped(consumer);

        // Its claim went with it: the partition's next failure is published.
        await PublishPrefetchedAsync(consumer, CreatePartition0Error(), epoch);
        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);
        try
        {
            await Assert.That(buffered.Count).IsEqualTo(1);
        }
        finally
        {
            foreach (PendingFetchData pending in buffered)
            {
                pending.Dispose();
            }
        }

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task UnpublishedErrorOfAFailedFetch_EndsItsBackoff()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // A response created the error, then its handling failed before publication.
        var error = (PendingFetchData)typeof(KafkaConsumer<string, string>)
            .GetMethod("CreateFetchPartitionError", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [s_partition0, 1, GetFetchBufferEpoch(consumer), KafkaException.FromErrorCode(ErrorCode.TopicAuthorizationFailed, "fetch failed")])!;
        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);

        consumer.DisposeCompletedFetchResults([Task.FromResult<List<PendingFetchData>?>([error])], 1);

        // The application never saw the error, so the partition must not sit out the backoff.
        await AssertBothPartitionsGrouped(consumer);

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task DroppingAnOlderError_KeepsANewerResponsesBackoff()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        var older = (PendingFetchData)typeof(KafkaConsumer<string, string>)
            .GetMethod("CreateFetchPartitionError", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [s_partition0, 1, GetFetchBufferEpoch(consumer), KafkaException.FromErrorCode(ErrorCode.TopicAuthorizationFailed, "fetch failed")])!;

        // An overlapping, newer response backed the partition off again before the older error
        // was discarded.
        Type type = typeof(KafkaConsumer<string, string>);
        var backoffs = (Dictionary<TopicPartition, long>)type
            .GetField("_partitionFetchBackoffs", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(consumer)!;
        lock (type.GetField("_partitionCacheLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(consumer)!)
        {
            backoffs[s_partition0] = older.FetchBackoffExpiresAt + 1;
        }

        consumer.DisposeCompletedFetchResults([Task.FromResult<List<PendingFetchData>?>([older])], 1);

        await Assert.That(backoffs.ContainsKey(s_partition0)).IsTrue();
        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task SeekAfterPartitionError_EndsTheBackoffAtOnce()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        DisposeAndReturn(await InvokeFetchFromBrokerAsync(consumer));
        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);

        // The recovery the error asks for must not wait out RetryBackoffMs (60 s here).
        consumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        await AssertBothPartitionsGrouped(consumer);

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task PrefetchFromBroker_TopicAuthorizationFailed_QueuesOneErrorPerFetchPosition()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // The prefetch loop does not stop, and a partition that keeps failing at the same position
        // holds one undelivered error in the buffer, not one per fetch.
        await InvokePrefetchFromBrokerAsync(consumer);
        await InvokePrefetchFromBrokerAsync(consumer);

        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);
        try
        {
            PendingFetchData[] errors = [.. buffered.Where(static p => p.TopicPartition == s_partition0)];
            await Assert.That(errors.Length).IsEqualTo(1);
            await Assert.That(errors[0].IsError).IsTrue();
        }
        finally
        {
            foreach (PendingFetchData pending in buffered)
            {
                pending.Dispose();
            }
        }

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    [Arguments(ErrorCode.KafkaStorageError)]
    [Arguments(ErrorCode.ReplicaNotAvailable)]
    [Arguments(ErrorCode.OffsetNotAvailable)]
    [Arguments(ErrorCode.UnknownServerError)]
    [Arguments(ErrorCode.LogDirNotFound)]
    public async Task FetchFromBroker_RetriableError_BacksOffPartitionAndRefreshesMetadata(ErrorCode errorCode)
    {
        using var harness = new Harness(errorCode);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        await AssertBothPartitionsGrouped(consumer);

        List<PendingFetchData>? pendingItems = await InvokeFetchFromBrokerAsync(consumer);
        DisposeAndReturn(pendingItems);

        // The errored partition leaves the fetch requests; the healthy one keeps fetching.
        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);

        // The topic's metadata refresh starts in the background.
        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task PrefetchFromBroker_RetriableError_BacksOffPartitionUntilBackoffExpires()
    {
        using var harness = new Harness(ErrorCode.KafkaStorageError);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        await AssertBothPartitionsGrouped(consumer);

        await InvokePrefetchFromBrokerAsync(consumer);

        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);

        // Once the backoff expires, the cached grouping is rebuilt and the partition returns.
        ExpireFetchBackoffs(consumer);
        await AssertBothPartitionsGrouped(consumer);

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task Resume_DuringFetchBackoff_DoesNotBypassBackoff()
    {
        using var harness = new Harness(ErrorCode.KafkaStorageError);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        await AssertBothPartitionsGrouped(consumer);
        consumer.Pause([s_partition0]);
        await InvokeGroupPartitionsByBrokerAsync(consumer);

        // Backing off a paused partition and then resuming it must not patch it into the cache.
        List<PendingFetchData>? pendingItems = await InvokeFetchFromBrokerAsync(consumer);
        DisposeAndReturn(pendingItems);
        await InvokeGroupPartitionsByBrokerAsync(consumer);
        consumer.Resume([s_partition0]);

        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);

        await harness.MetadataRefreshRequested.Task;
        harness.FailMetadataRefresh();
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    private static async Task AssertBothPartitionsGrouped(KafkaConsumer<string, string> consumer)
    {
        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition0, s_partition1]);
    }

    private sealed class Harness : IDisposable
    {
        private readonly TaskCompletionSource<IKafkaConnection> _metadataConnection =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Harness(ErrorCode partition0Error)
        {
            Pool = Substitute.For<IConnectionPool>();
            IKafkaConnection fetchConnection = Substitute.For<IKafkaConnection>();
            fetchConnection.SendAsync<FetchRequest, FetchResponse>(
                    Arg.Any<FetchRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ => ValueTask.FromResult(CreateFetchResponse(partition0Error)));
            Pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(fetchConnection));

            // Metadata refreshes park until the test releases them, so the test can observe
            // that one started without racing its completion.
            Pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(_ => OnMetadataConnectionRequested());
            Pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(_ => OnMetadataConnectionRequested());
        }

        public IConnectionPool Pool
        {
            get;
        }

        public TaskCompletionSource MetadataRefreshRequested
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MetadataManager CreateMetadataManager()
        {
            var metadataManager = new MetadataManager(Pool, ["localhost:9092"]);
            metadataManager.SetApiVersion(ApiKey.Fetch, FetchRequest.LowestSupportedVersion, FetchRequest.HighestSupportedVersion);
            metadataManager.Metadata.Update(CreateMetadataResponse());
            return metadataManager;
        }

        public KafkaConsumer<string, string> CreateConsumer(
            MetadataManager metadataManager,
            AutoOffsetReset autoOffsetReset = AutoOffsetReset.Latest)
        {
            var consumer = new KafkaConsumer<string, string>(
                new ConsumerOptions
                {
                    BootstrapServers = ["localhost:9092"],
                    ClientId = "test-consumer",
                    AutoOffsetReset = autoOffsetReset,
                    // Long enough that the backoff never expires on its own during a test.
                    RetryBackoffMs = 60_000,
                    RetryBackoffMaxMs = 60_000
                },
                Serializers.String,
                Serializers.String,
                Pool,
                metadataManager);
            consumer.IncrementalAssign(
            [
                new TopicPartitionOffset(Topic, 0, 0),
                new TopicPartitionOffset(Topic, 1, 0)
            ]);
            return consumer;
        }

        public void FailMetadataRefresh()
        {
            if (_metadataConnection.TrySetException(new InvalidOperationException("stop refresh")))
            {
                // Tests that never start a refresh leave nothing awaiting this fault; mark it observed.
                _ = _metadataConnection.Task.Exception;
            }
        }

        public void Dispose()
        {
            FailMetadataRefresh();
        }

        private ValueTask<IKafkaConnection> OnMetadataConnectionRequested()
        {
            MetadataRefreshRequested.TrySetResult();
            return new ValueTask<IKafkaConnection>(_metadataConnection.Task);
        }
    }

    private static FetchResponse CreateFetchResponse(ErrorCode partition0Error)
    {
        return new()
        {
            Responses =
            [
                new FetchResponseTopic
                {
                    Topic = Topic,
                    Partitions =
                    [
                        new FetchResponsePartition
                        {
                            PartitionIndex = 0,
                            ErrorCode = partition0Error,
                            HighWatermark = -1
                        },
                        new FetchResponsePartition
                        {
                            PartitionIndex = 1,
                            HighWatermark = 1,
                            Records =
                            [
                                new RecordBatch
                                {
                                    BaseOffset = 0,
                                    Records = [new Record { OffsetDelta = 0, Value = "healthy"u8.ToArray() }]
                                }
                            ]
                        }
                    ]
                }
            ]
        };
    }

    private static MetadataResponse CreateMetadataResponse()
    {
        return new()
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions =
                    [
                        CreatePartitionMetadata(0),
                        CreatePartitionMetadata(1)
                    ]
                }
            ]
        };
    }

    private static PartitionMetadata CreatePartitionMetadata(int partition)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            PartitionIndex = partition,
            LeaderId = 1,
            LeaderEpoch = 5,
            ReplicaNodes = [1],
            IsrNodes = [1]
        };
    }

    private static async ValueTask<List<PendingFetchData>?> InvokeFetchFromBrokerAsync(
        KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("FetchFromBrokerAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("FetchFromBrokerAsync method not found");

        object? result = method.Invoke(
            consumer,
            [1, new List<TopicPartition> { s_partition0, s_partition1 }, GetFetchBufferEpoch(consumer), CancellationToken.None]);
        if (result is not ValueTask<List<PendingFetchData>?> valueTask)
        {
            throw new InvalidOperationException("FetchFromBrokerAsync returned unexpected type");
        }

        return await valueTask.ConfigureAwait(false);
    }

    private static async ValueTask InvokePrefetchFromBrokerAsync(KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("PrefetchFromBrokerAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("PrefetchFromBrokerAsync method not found");

        // Only partition 0 is fetched so the response yields no records to write to the
        // prefetch channel, which this harness does not start.
        object? result = method.Invoke(
            consumer,
            [1, new List<TopicPartition> { s_partition0 }, 0, 1, 0, GetFetchBufferEpoch(consumer), CancellationToken.None]);
        if (result is not ValueTask valueTask)
        {
            throw new InvalidOperationException("PrefetchFromBrokerAsync returned unexpected type");
        }

        await valueTask.ConfigureAwait(false);
    }

    private static async ValueTask<Dictionary<int, List<TopicPartition>>> InvokeGroupPartitionsByBrokerAsync(
        KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("GroupPartitionsByBrokerAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("GroupPartitionsByBrokerAsync method not found");

        object? result = method.Invoke(consumer, [CancellationToken.None]);
        if (result is not ValueTask<Dictionary<int, List<TopicPartition>>> valueTask)
        {
            throw new InvalidOperationException("GroupPartitionsByBrokerAsync returned unexpected type");
        }

        return await valueTask.ConfigureAwait(false);
    }

    private static void ExpireFetchBackoffs(KafkaConsumer<string, string> consumer)
    {
        Type type = typeof(KafkaConsumer<string, string>);
        var backoffs = (Dictionary<TopicPartition, long>)(type
            .GetField("_partitionFetchBackoffs", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_partitionFetchBackoffs field not found"))
            .GetValue(consumer)!;
        object cacheLock = (type
            .GetField("_partitionCacheLock", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_partitionCacheLock field not found"))
            .GetValue(consumer)!;

        // Rewind the deadline instead of waiting for it, and leave the cached grouping in place:
        // the cache must expire by itself when the earliest backoff ends.
        lock (cacheLock)
        {
            foreach (TopicPartition partition in backoffs.Keys.ToList())
            {
                backoffs[partition] = 0;
            }
        }

        FieldInfo cacheField = type.GetField("_cachedPartitionsByBroker", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_cachedPartitionsByBroker field not found");
        object cached = cacheField.GetValue(consumer)
            ?? throw new InvalidOperationException("Expected a cached partition grouping");
        Type entryType = cached.GetType();
        PropertyInfo expiry = entryType.GetProperty("ExpiresAtTimestamp")
            ?? throw new InvalidOperationException("ExpiresAtTimestamp not found");
        if ((long)expiry.GetValue(cached)! == long.MaxValue)
        {
            throw new InvalidOperationException("Cached grouping does not record the backoff expiry");
        }

        lock (cacheLock)
        {
            object? rewound = Activator.CreateInstance(
                entryType,
                entryType.GetProperty("PartitionsByBroker")!.GetValue(cached),
                0L,
                entryType.GetProperty("MetadataLastRefreshed")!.GetValue(cached));
            cacheField.SetValue(consumer, rewound);
        }
    }

    /// <summary>
    /// Partition 0's error is a queued item of its own that throws when delivered; partition 1's
    /// records from the same response are queued as well.
    /// </summary>
    private static async Task<TException?> AssertPartition0ErrorAndPartition1RecordsAsync<TException>(
        List<PendingFetchData>? pendingItems)
        where TException : KafkaException
    {
        await Assert.That(pendingItems).IsNotNull();
        PendingFetchData error = pendingItems!.Single(static p => p.TopicPartition == s_partition0);
        PendingFetchData healthy = pendingItems.Single(static p => p.TopicPartition == s_partition1);
        await Assert.That(error.IsError).IsTrue();
        await Assert.That(healthy.IsError).IsFalse();
        await Assert.That(healthy.GetBatches().Count).IsEqualTo(1);

        return await Assert.That(() => error.EagerParseAll()).Throws<TException>();
    }

    /// <summary>
    /// Delivers a queued error as a consume call does: at the head of the pending queue, the
    /// parse throws it and removes the item.
    /// </summary>
    private static void DeliverQueuedError(KafkaConsumer<string, string> consumer, PendingFetchData error)
    {
        Type type = typeof(KafkaConsumer<string, string>);
        var pendingFetches = (Queue<PendingFetchData>)type
            .GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(consumer)!;
        pendingFetches.Enqueue(error);
        type.GetField("_pendingFetchDepth", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(consumer, 1);

        MethodInfo parse = type.GetMethod(
            "EagerParsePendingOrRemove",
            BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(PendingFetchData)])!;
        try
        {
            parse.Invoke(consumer, [error]);
            throw new InvalidOperationException("The queued error was not thrown.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is KafkaException)
        {
        }
    }

    /// <summary>A partition error as <c>CreateFetchPartitionError</c> creates it: backed off, so it claims its position.</summary>
    private static PendingFetchData CreatePartition0Error()
    {
        PendingFetchData error = PendingFetchData.CreateError(
            Topic,
            0,
            KafkaException.FromErrorCode(ErrorCode.TopicAuthorizationFailed, "fetch failed"));
        error.ClaimsFetchPosition = true;
        return error;
    }

    private static PendingFetchData CreatePartition0ParseError()
    {
        return PendingFetchData.CreateError(Topic, 0, new ConsumeException("Failed to parse record batch for test-topic-0"));
    }

    private static async Task PublishPrefetchedAsync(
        KafkaConsumer<string, string> consumer,
        PendingFetchData pending,
        int fetchBufferEpoch)
    {
        var write = (ValueTask)(typeof(KafkaConsumer<string, string>)
            .GetMethod("WritePrefetchedItemsAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("WritePrefetchedItemsAsync method not found"))
            .Invoke(consumer, [new List<PendingFetchData> { pending }, fetchBufferEpoch, CancellationToken.None])!;
        await write;
    }

    private static List<PendingFetchData> DrainPrefetchBuffer(KafkaConsumer<string, string> consumer)
    {
        var buffer = (MpscFetchBuffer)(typeof(KafkaConsumer<string, string>)
            .GetField("_prefetchBuffer", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_prefetchBuffer field not found"))
            .GetValue(consumer)!;

        var items = new List<PendingFetchData>();
        while (buffer.TryRead(out PendingFetchData? item))
        {
            items.Add(item);
        }

        return items;
    }

    private static ConcurrentDictionary<TopicPartition, long> GetFetchPositions(KafkaConsumer<string, string> consumer)
    {
        return (ConcurrentDictionary<TopicPartition, long>)(typeof(KafkaConsumer<string, string>)
            .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fetchPositions field not found"))
            .GetValue(consumer)!;
    }

    private static int GetFetchBufferEpoch(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_fetchBufferEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fetchBufferEpoch field not found.");

        return (int)field.GetValue(consumer)!;
    }

    private static async Task WaitForLeaderRefreshToDrainAsync(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>)
            .GetField("_pendingLeaderRefreshTasks", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingLeaderRefreshTasks field not found");

        var pending = (ConcurrentDictionary<string, Task>)field.GetValue(consumer)!;
        if (pending.TryGetValue(Topic, out Task? task))
        {
            await task.ConfigureAwait(false);
        }
    }

    private static void DisposeAndReturn(List<PendingFetchData>? pendingItems)
    {
        if (pendingItems is null)
        {
            return;
        }

        try
        {
            foreach (PendingFetchData pending in pendingItems)
            {
                pending.Dispose();
            }
        }
        finally
        {
            ConsumerFetchPools.ReturnPendingFetchDataList(pendingItems);
        }
    }
}
