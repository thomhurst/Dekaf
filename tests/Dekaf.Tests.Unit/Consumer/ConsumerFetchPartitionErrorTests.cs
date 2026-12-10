using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Dekaf.Compression;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.Protocol;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Fetch partition errors without a dedicated recovery path (#3718): non-retriable codes reach the
/// application as that partition's error while the other partitions keep fetching (#4280). Every
/// code backs the partition off instead of refetching it in a tight loop; only retriable codes
/// also refresh its metadata, which cannot fix a non-retriable one (#4384).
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
    public async Task NonRetriableExceptionEscapingThePrefetchLoop_StopsPrefetch(ErrorCode errorCode)
    {
        // A fetch partition error with one of these codes is queued for its partition and never
        // escapes the prefetch loop; the same exception thrown from anywhere else in the loop
        // still ends it.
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
        await AssertNoLeaderRefreshScheduledAsync(consumer);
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
        await AssertNoLeaderRefreshScheduledAsync(consumer);
    }

    [Test]
    [Arguments(ErrorCode.TopicAuthorizationFailed)]
    [Arguments(ErrorCode.ClusterAuthorizationFailed)]
    [Arguments(ErrorCode.UnsupportedCompressionType)]
    [Arguments(ErrorCode.UnsupportedVersion)]
    public async Task FetchFromBroker_FatalPartitionError_BacksOffWithoutAMetadataRefresh(ErrorCode errorCode)
    {
        using var harness = new Harness(errorCode);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        DisposeAndReturn(await InvokeFetchFromBrokerAsync(consumer));

        // The error recurs once per RetryBackoffMs. A refresh cannot fix it, so none is scheduled,
        // where a retriable error schedules one (FetchFromBroker_RetriableError_BacksOffPartitionAndRefreshesMetadata).
        Dictionary<int, List<TopicPartition>> grouped = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(grouped[1]).IsEquivalentTo([s_partition1]);
        await AssertNoLeaderRefreshScheduledAsync(consumer);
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
    public async Task OversizedBatchError_HoldsThePartitionUntilDeliveredThenPacesTheRefetch()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);
        await AssertBothPartitionsGrouped(consumer);

        // Refetching an oversized batch would only decompress it again, so the partition waits for
        // the application to see the error.
        int epoch = GetFetchBufferEpoch(consumer);
        PendingFetchData error = CreateOversizedBatchError(consumer, epoch);
        await Assert.That(error.HoldsPartitionFetch).IsTrue();
        long heldUntil = GetFetchBackoffs(consumer)[s_partition0];
        await PublishPrefetchedAsync(consumer, error, epoch);
        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);
        await Assert.That(buffered.Count).IsEqualTo(1);

        Dictionary<int, List<TopicPartition>> held = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(held[1]).IsEquivalentTo([s_partition1]);

        // Delivery replaces the hold with RetryBackoffMs (60 s here) from then: an application that
        // catches the error and consumes again does not make the consumer decompress the batch back to back.
        long retryBackoff = 60 * Stopwatch.Frequency;
        long before = Stopwatch.GetTimestamp();
        DeliverQueuedError(consumer, buffered[0]);
        long after = Stopwatch.GetTimestamp();
        long retryAt = GetFetchBackoffs(consumer)[s_partition0];
        await Assert.That(retryAt).IsNotEqualTo(heldUntil);
        await Assert.That(retryAt).IsBetween(before + retryBackoff, after + retryBackoff);

        Dictionary<int, List<TopicPartition>> paced = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(paced[1]).IsEquivalentTo([s_partition1]);
        ExpireFetchBackoffs(consumer);
        await AssertBothPartitionsGrouped(consumer);
    }

    [Test]
    public async Task MissingCodecAfterReadableBatches_QueuesThemBeforeTheHeldError()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // The batch at offset 0 parsed; the one at offset 1 uses a codec that is not registered. The
        // application gets the readable batch first, then the error, held like an oversized batch's.
        List<PendingFetchData> pending = AddRecordParseFailure(
            consumer,
            [new RecordBatch { BaseOffset = 0, Records = [new Record { OffsetDelta = 0, Value = "v"u8.ToArray() }] }],
            new CompressionCodecNotRegisteredException(CompressionType.Zstd, baseOffset: 1),
            out bool recordsDetached);
        try
        {
            await Assert.That(pending.Count).IsEqualTo(2);
            await Assert.That(pending[0].IsError).IsFalse();
            await Assert.That(pending[1].IsError).IsTrue();
            await Assert.That(pending[1].HoldsPartitionFetch).IsTrue();
            await Assert.That(recordsDetached).IsTrue();
            await Assert.That(GetFetchBackoffs(consumer).ContainsKey(s_partition0)).IsTrue();
        }
        finally
        {
            foreach (PendingFetchData item in pending)
            {
                item.Dispose();
            }
        }
    }

    [Test]
    public async Task MissingCodecWithoutABatchOffset_QueuesOnlyTheError()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        List<PendingFetchData> pending = AddRecordParseFailure(
            consumer,
            null,
            new CompressionCodecNotRegisteredException(CompressionType.Zstd),
            out _);
        try
        {
            await Assert.That(pending.Count).IsEqualTo(1);
            await Assert.That(pending[0].IsError).IsTrue();
            await Assert.That(pending[0].HoldsPartitionFetch).IsFalse();
        }
        finally
        {
            foreach (PendingFetchData item in pending)
            {
                item.Dispose();
            }
        }
    }

    [Test]
    public async Task OversizedBatchError_DuplicateFromAnOverlappingResponse_DoesNotOutlastDelivery()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // Two responses for the same position each hold the partition. Prefetch publishes the first
        // error and drops the second, whose hold rewrote the first one's.
        int epoch = GetFetchBufferEpoch(consumer);
        PendingFetchData first = CreateOversizedBatchError(consumer, epoch);
        PendingFetchData duplicate = CreateOversizedBatchError(consumer, epoch);
        long rewrittenHold = GetFetchBackoffs(consumer)[s_partition0];
        await PublishPrefetchedAsync(consumer, first, epoch);
        await PublishPrefetchedAsync(consumer, duplicate, epoch);
        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);
        await Assert.That(buffered.Count).IsEqualTo(1);

        // Delivering the published error still ends the hold, so RetryBackoffMs paces the refetch.
        long before = Stopwatch.GetTimestamp();
        DeliverQueuedError(consumer, buffered[0]);
        long after = Stopwatch.GetTimestamp();
        long retryAt = GetFetchBackoffs(consumer)[s_partition0];
        long retryBackoff = 60 * Stopwatch.Frequency;
        await Assert.That(retryAt).IsNotEqualTo(rewrittenHold);
        await Assert.That(retryAt).IsBetween(before + retryBackoff, after + retryBackoff);
    }

    [Test]
    public async Task OversizedBatchError_RepeatedForOneBatch_DoublesTheWaitUntilThePositionChanges()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager, retryBackoffMs: 5_000);

        // An application that catches the error and polls on without seeking: each repeat waits twice as
        // long, up to the hold's 30 s, so the batch is decompressed ever more rarely.
        long[] expected = [5_000, 10_000, 20_000, 30_000, 30_000];
        foreach (long expectedMs in expected)
        {
            long waitMs = await DeliverOversizedBatchErrorAsync(consumer, batchOffset: 5);
            await Assert.That(waitMs).IsBetween(expectedMs - 1_000, expectedMs);
        }

        // Another batch starts over.
        long otherWaitMs = await DeliverOversizedBatchErrorAsync(consumer, batchOffset: 9);
        await Assert.That(otherWaitMs).IsBetween(4_000, 5_000);
        long againWaitMs = await DeliverOversizedBatchErrorAsync(consumer, batchOffset: 9);
        await Assert.That(againWaitMs).IsBetween(9_000, 10_000);

        // So does the same batch after a seek replaces the position.
        consumer.Seek(new TopicPartitionOffset(Topic, 0, 9));
        long seekWaitMs = await DeliverOversizedBatchErrorAsync(consumer, batchOffset: 9);
        await Assert.That(seekWaitMs).IsBetween(4_000, 5_000);
    }

    [Test]
    public async Task EmptyPartition_PastTheSnapshotEnd_EndsTheSnapshot()
    {
        // Partition 0 has records up to 10, past the snapshot end of 5, but the response carries none of them.
        using var harness = new Harness(ErrorCode.None, () =>
        {
            FetchResponse response = CreateFetchResponse(ErrorCode.None);
            FetchResponsePartition partition0 = response.Responses[0].Partitions[0];
            partition0.HighWatermark = 10;
            partition0.LastStableOffset = 10;
            return response;
        });
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);
        typeof(KafkaConsumer<string, string>)
            .GetField("_activeSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(consumer, new SnapshotConsumeState(new Dictionary<TopicPartition, long>
            {
                [s_partition0] = 5,
                [s_partition1] = 100
            }));

        List<PendingFetchData>? pendingItems = await InvokeFetchFromBrokerAsync(consumer);
        bool endsPartition0 = pendingItems?.Exists(static item =>
            item.IsSnapshotEnd && item.PartitionIndex == 0) ?? false;
        DisposeAndReturn(pendingItems);

        await Assert.That(endsPartition0).IsTrue();
    }

    [Test]
    public async Task UndecodableBatch_FoundWhenItsFetchIsDelivered_DeliversTheBatchesBeforeItThenItsError()
    {
        // The partition's fetch position is already past the response, and a later fetch of it is queued.
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);
        CompressionCodecRegistry codecs = DecompressedBatchLimitTests.CreateRegistry();
        byte[] good = DecompressedBatchLimitTests.CreateBatch(
            DecompressedBatchLimitTests.Compress(codecs, CompressionType.Gzip, DecompressedBatchLimitTests.ValidRecord),
            CompressionType.Gzip,
            baseOffset: 30,
            lastOffsetDelta: 11);
        byte[] oversized = DecompressedBatchLimitTests.CreateBatch(
            DecompressedBatchLimitTests.Compress(codecs, CompressionType.Gzip, new byte[16 * 1024 * 1024]),
            CompressionType.Gzip,
            baseOffset: 42,
            lastOffsetDelta: 9);
        byte[] later = DecompressedBatchLimitTests.CreateBatch(DecompressedBatchLimitTests.ValidRecord, CompressionType.None, baseOffset: 60);
        byte[] otherPartition = DecompressedBatchLimitTests.CreateBatch(DecompressedBatchLimitTests.ValidRecord, CompressionType.None, baseOffset: 0);
        byte[] headResponse = DecompressedBatchLimitTests.CreateFetchResponse([.. good, .. oversized], otherPartition);
        byte[] laterResponse = DecompressedBatchLimitTests.CreateFetchResponse(later, otherPartition);
        using var pool = new FetchBufferMemoryPool(256L * 1024 * 1024);
        await Assert.That(pool.TryReserve(headResponse.Length)).IsTrue();
        await Assert.That(pool.TryReserve(laterResponse.Length)).IsTrue();
        PendingFetchData head = DecompressedBatchLimitTests.CreatePendingFetch(pool, headResponse, 30, Topic);
        PendingFetchData laterFetch = DecompressedBatchLimitTests.CreatePendingFetch(pool, laterResponse, 60, Topic);
        PendingFetchData other = PendingFetchData.Create(Topic, 1, []);

        Type type = typeof(KafkaConsumer<string, string>);
        var pendingFetches = (Queue<PendingFetchData>)type
            .GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(consumer)!;
        MethodInfo enqueue = type.GetMethod("EnqueuePendingFetch", BindingFlags.NonPublic | BindingFlags.Instance)!;
        enqueue.Invoke(consumer, [head]);
        enqueue.Invoke(consumer, [other]);
        enqueue.Invoke(consumer, [laterFetch]);
        GetFetchPositions(consumer)[s_partition0] = 61;
        MethodInfo parse = type.GetMethod(
            "EagerParsePendingOrRemove",
            BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(PendingFetchData)])!;
        parse.Invoke(consumer, [head]);

        PendingFetchData[] queued = [.. pendingFetches];
        int keptBatches = head.GetBatches().Count;
        bool delivered = head.MoveNext();
        long deliveredOffset = head.CurrentBaseOffset + head.CurrentRecord.OffsetDelta;
        bool more = head.MoveNext();

        // The batches before the oversized one stay with the fetch, the partition's later fetch is dropped, and
        // the error follows, holding the partition until it is delivered, after which it is fetched from 42.
        await Assert.That(queued.Length).IsEqualTo(3);
        await Assert.That(queued[0]).IsSameReferenceAs(head);
        await Assert.That(queued[1]).IsSameReferenceAs(other);
        await Assert.That(queued[2].IsError).IsTrue();
        await Assert.That(queued[2].HoldsPartitionFetch).IsTrue();
        await Assert.That(keptBatches).IsEqualTo(1);
        await Assert.That(delivered).IsTrue();
        await Assert.That(deliveredOffset).IsEqualTo(30);
        await Assert.That(more).IsFalse();
        await Assert.That(GetFetchPositions(consumer)[s_partition0]).IsEqualTo(42);
        await Assert.That(GetFetchBackoffs(consumer).ContainsKey(s_partition0)).IsTrue();

        pendingFetches.Dequeue().Dispose();
        pendingFetches.Dequeue().Dispose();
        Exception? error = null;
        try
        {
            parse.Invoke(consumer, [pendingFetches.Peek()]);
        }
        catch (TargetInvocationException ex)
        {
            error = ex.InnerException;
        }

        await Assert.That(error).IsTypeOf<ConsumeException>();
        await Assert.That(error!.InnerException).IsTypeOf<DecompressedBatchTooLargeException>();
        await Assert.That(((ConsumeException)error).SkipOffset).IsEqualTo(new TopicPartitionOffset(Topic, 0, 52));
        await Assert.That(pool.UsedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task UndecodableBatch_FoundAgainEachTimeItsFetchIsDelivered_DoublesTheWait()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager, retryBackoffMs: 5_000);
        CompressionCodecRegistry codecs = DecompressedBatchLimitTests.CreateRegistry();
        byte[] good = DecompressedBatchLimitTests.CreateBatch(
            DecompressedBatchLimitTests.Compress(codecs, CompressionType.Gzip, DecompressedBatchLimitTests.ValidRecord),
            CompressionType.Gzip,
            baseOffset: 30,
            lastOffsetDelta: 11);
        byte[] oversized = DecompressedBatchLimitTests.CreateBatch(
            DecompressedBatchLimitTests.Compress(codecs, CompressionType.Gzip, new byte[16 * 1024 * 1024]),
            CompressionType.Gzip,
            baseOffset: 42,
            lastOffsetDelta: 9);
        byte[] otherPartition = DecompressedBatchLimitTests.CreateBatch(DecompressedBatchLimitTests.ValidRecord, CompressionType.None, baseOffset: 0);
        byte[] response = DecompressedBatchLimitTests.CreateFetchResponse([.. good, .. oversized], otherPartition);
        using var pool = new FetchBufferMemoryPool(256L * 1024 * 1024);

        Type type = typeof(KafkaConsumer<string, string>);
        var pendingFetches = (Queue<PendingFetchData>)type
            .GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(consumer)!;
        MethodInfo enqueue = type.GetMethod("EnqueuePendingFetch", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo parse = type.GetMethod(
            "EagerParsePendingOrRemove",
            BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(PendingFetchData)])!;

        // An application that catches each error and polls on without seeking fetches the same batch again, and
        // finds it undecodable again only once delivery reaches it: each repeat still waits twice as long.
        long[] expected = [5_000, 10_000, 20_000];
        foreach (long expectedMs in expected)
        {
            await Assert.That(pool.TryReserve(response.Length)).IsTrue();
            PendingFetchData head = DecompressedBatchLimitTests.CreatePendingFetch(pool, response, 30, Topic);
            enqueue.Invoke(consumer, [head]);
            GetFetchPositions(consumer)[s_partition0] = 52;
            parse.Invoke(consumer, [head]);
            pendingFetches.Dequeue().Dispose();

            try
            {
                parse.Invoke(consumer, [pendingFetches.Peek()]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is ConsumeException)
            {
            }

            long after = Stopwatch.GetTimestamp();
            long waitMs = (GetFetchBackoffs(consumer)[s_partition0] - after) * 1000 / Stopwatch.Frequency;
            await Assert.That(pendingFetches.Count).IsEqualTo(0);
            await Assert.That(waitMs).IsBetween(expectedMs - 1_000, expectedMs);
        }
    }

    [Test]
    public async Task OversizedBatchError_DeliveredAfterAnotherBackoff_LeavesThatBackoff()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        int epoch = GetFetchBufferEpoch(consumer);
        PendingFetchData error = CreateOversizedBatchError(consumer, epoch);
        await PublishPrefetchedAsync(consumer, error, epoch);
        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);

        // A later error backs the partition off on its own terms; delivering the old error must not end it.
        long otherBackoff = GetFetchBackoffs(consumer)[s_partition0] + 1;
        GetFetchBackoffs(consumer)[s_partition0] = otherBackoff;
        DeliverQueuedError(consumer, buffered[0]);

        await Assert.That(GetFetchBackoffs(consumer)[s_partition0]).IsEqualTo(otherBackoff);
    }

    [Test]
    public async Task ClearDrainingAnUndeliveredError_ReleasesItsClaim()
    {
        using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
        await using MetadataManager metadataManager = harness.CreateMetadataManager();
        await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);

        // An error waits in the prefetch buffer, and a clear's drain drops it undelivered.
        int epoch = GetFetchBufferEpoch(consumer);
        await PublishPrefetchedAsync(consumer, CreatePartition0Error(), epoch);
        typeof(KafkaConsumer<string, string>)
            .GetMethod("DrainPrefetchBufferForPartitionsCore", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [new HashSet<TopicPartition> { s_partition0 }]);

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
    }

    /// <summary>
    /// The claim rule after every step of seeded random sequences of what publishes, delivers and
    /// drops partition errors: every claim is held by a queued error with its value, no two
    /// queued errors share a partition and a position, and an error at a position no queued error
    /// holds is published unless its fetch is stale. A claim has no expiry, so a leaked one would
    /// silence its partition until a seek.
    /// </summary>
    [Test]
    public async Task ClaimRule_HoldsAfterEveryStepOfRandomSequences()
    {
        Type type = typeof(KafkaConsumer<string, string>);
        MethodInfo isStale = type.GetMethod("ShouldDropStaleFetchPartition", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo drain = type.GetMethod("DrainPrefetchBufferForPartitionsCore", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo clear = type.GetMethod("ClearFetchBuffer", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo deliver = type.GetMethod("EagerParsePendingOrRemove", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(PendingFetchData)])!;
        FieldInfo pendingFetches = type.GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)!;
        TopicPartition[] partitions = [s_partition0, s_partition1];

        for (int seed = 0; seed < 25; seed++)
        {
            var random = new Random(seed);
            using var harness = new Harness(ErrorCode.TopicAuthorizationFailed);
            await using MetadataManager metadataManager = harness.CreateMetadataManager();
            await using KafkaConsumer<string, string> consumer = harness.CreateConsumer(metadataManager);
            var consumerQueue = (Queue<PendingFetchData>)pendingFetches.GetValue(consumer)!;
            int epochBeforeLastClear = GetFetchBufferEpoch(consumer);

            for (int step = 0; step < 200; step++)
            {
                TopicPartition partition = partitions[random.Next(partitions.Length)];
                int operation = random.Next(7);
                string? violation = null;
                switch (operation)
                {
                    case 0:
                        // A response's error, fetched now or before the last clear.
                        List<PendingFetchData> before = SnapshotQueuedFetches(consumer);
                        if (before.Count < 8)
                        {
                            int epoch = random.Next(2) == 0 ? GetFetchBufferEpoch(consumer) : epochBeforeLastClear;
                            long position = GetFetchPositions(consumer).GetValueOrDefault(partition, -1);
                            bool published = !(bool)isStale.Invoke(consumer, [partition, epoch])!
                                && !before.Exists(p => p.TopicPartition == partition && p.ClaimedErrorPosition == position);
                            await PublishPrefetchedAsync(consumer, CreatePartitionError(partition), epoch);
                            if (SnapshotQueuedFetches(consumer).Count != before.Count + (published ? 1 : 0))
                            {
                                violation = published ? "an error at an unclaimed position was dropped" : "a duplicate or stale error was published";
                            }
                        }

                        break;
                    case 1:
                        // A response with records advanced the fetch position.
                        GetFetchPositions(consumer)[partition] += 1;
                        break;
                    case 2:
                        // The consumer takes the prefetched items.
                        drain.Invoke(consumer, [new HashSet<TopicPartition>()]);
                        break;
                    case 3:
                        if (consumerQueue.TryPeek(out PendingFetchData? head))
                        {
                            try
                            {
                                deliver.Invoke(consumer, [head]);
                                violation = "a queued error was not thrown";
                            }
                            catch (TargetInvocationException ex) when (ex.InnerException is KafkaException)
                            {
                            }
                        }

                        break;
                    case 4:
                        epochBeforeLastClear = GetFetchBufferEpoch(consumer);
                        consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, random.Next(3)));
                        break;
                    case 5:
                        epochBeforeLastClear = GetFetchBufferEpoch(consumer);
                        clear.Invoke(consumer, null);
                        break;
                    default:
                        // A rebalance drops the partition's prefetched items.
                        drain.Invoke(consumer, [new HashSet<TopicPartition> { partition }]);
                        break;
                }

                violation ??= FindClaimRuleViolation(consumer, SnapshotQueuedFetches(consumer));
                await Assert.That(violation is null ? null : $"seed {seed}, step {step}, operation {operation} on {partition}: {violation}").IsNull();
            }

            clear.Invoke(consumer, null);
        }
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

        await AssertNoLeaderRefreshScheduledAsync(consumer);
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

        public Harness(ErrorCode partition0Error, Func<FetchResponse>? createResponse = null)
        {
            Pool = Substitute.For<IConnectionPool>();
            IKafkaConnection fetchConnection = Substitute.For<IKafkaConnection>();
            fetchConnection.SendAsync<FetchRequest, FetchResponse>(
                    Arg.Any<FetchRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ => ValueTask.FromResult(createResponse?.Invoke() ?? CreateFetchResponse(partition0Error)));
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
            AutoOffsetReset autoOffsetReset = AutoOffsetReset.Latest,
            int retryBackoffMs = 60_000)
        {
            var consumer = new KafkaConsumer<string, string>(
                new ConsumerOptions
                {
                    BootstrapServers = ["localhost:9092"],
                    ClientId = "test-consumer",
                    AutoOffsetReset = autoOffsetReset,
                    // Long enough that the backoff never expires on its own during a test.
                    RetryBackoffMs = retryBackoffMs,
                    RetryBackoffMaxMs = Math.Max(retryBackoffMs, 60_000)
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

    /// <summary>
    /// Queues a parse failure of partition 0 as a fetch response does, with <paramref name="readable"/>
    /// as the batches parsed before the failing one.
    /// </summary>
    private static List<PendingFetchData> AddRecordParseFailure(
        KafkaConsumer<string, string> consumer,
        List<RecordBatch>? readable,
        Exception parseError,
        out bool recordsDetached)
    {
        var response = FetchResponsePartition.Rent();
        response.PartitionIndex = 0;
        response.Records = readable;
        var pending = new List<PendingFetchData>();
        try
        {
            typeof(KafkaConsumer<string, string>)
                .GetMethod("AddRecordParseFailure", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(consumer, [pending, s_partition0, GetFetchBufferEpoch(consumer), response, "test", null, parseError]);
            recordsDetached = response.Records is null;
        }
        finally
        {
            response.ReturnToPool();
        }

        return pending;
    }

    /// <summary>As the consumer queues a batch over the decompression limit.</summary>
    private static PendingFetchData CreateOversizedBatchError(
        KafkaConsumer<string, string> consumer,
        int epoch,
        long batchOffset = 5)
    {
        return (PendingFetchData)typeof(KafkaConsumer<string, string>)
            .GetMethod("CreateOversizedBatchError", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [s_partition0, epoch, batchOffset, KafkaException.FromErrorCode(ErrorCode.None, "too large")])!;
    }

    /// <summary>
    /// Holds partition 0 for an oversized batch at <paramref name="batchOffset"/>, delivers the error, and
    /// returns the wait in milliseconds before the partition is fetched again, measured from just after the
    /// delivery, so at most the delivery's own duration short of the wait it installed.
    /// </summary>
    private static async Task<long> DeliverOversizedBatchErrorAsync(
        KafkaConsumer<string, string> consumer,
        long batchOffset)
    {
        int epoch = GetFetchBufferEpoch(consumer);
        await PublishPrefetchedAsync(consumer, CreateOversizedBatchError(consumer, epoch, batchOffset), epoch);
        List<PendingFetchData> buffered = DrainPrefetchBuffer(consumer);
        DeliverQueuedError(consumer, buffered[0]);
        long after = Stopwatch.GetTimestamp();
        return (GetFetchBackoffs(consumer)[s_partition0] - after) * 1000 / Stopwatch.Frequency;
    }

    private static Dictionary<TopicPartition, long> GetFetchBackoffs(KafkaConsumer<string, string> consumer)
    {
        return (Dictionary<TopicPartition, long>)typeof(KafkaConsumer<string, string>)
            .GetField("_partitionFetchBackoffs", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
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

    private static PendingFetchData CreatePartition0Error()
    {
        return CreatePartitionError(s_partition0);
    }

    /// <summary>A partition error as <c>CreateFetchPartitionError</c> creates it: backed off, so it claims its position.</summary>
    private static PendingFetchData CreatePartitionError(TopicPartition partition)
    {
        var error = PendingFetchData.CreateError(
            partition.Topic,
            partition.Partition,
            KafkaException.FromErrorCode(ErrorCode.TopicAuthorizationFailed, "fetch failed"));
        error.ClaimsFetchPosition = true;
        return error;
    }

    /// <summary>
    /// The items in the prefetch buffer, read and written back in order, then those in the
    /// consumer's queue. Single-threaded tests only.
    /// </summary>
    private static List<PendingFetchData> SnapshotQueuedFetches(KafkaConsumer<string, string> consumer)
    {
        Type type = typeof(KafkaConsumer<string, string>);
        var buffer = (MpscFetchBuffer)type.GetField("_prefetchBuffer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(consumer)!;
        List<PendingFetchData> items = DrainPrefetchBuffer(consumer);
        foreach (PendingFetchData item in items)
        {
            buffer.TryWrite(item);
        }

        items.AddRange((Queue<PendingFetchData>)type.GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(consumer)!);
        return items;
    }

    /// <summary>The claim rule of <c>_queuedFetchErrorPositions</c>; null when it holds.</summary>
    private static string? FindClaimRuleViolation(KafkaConsumer<string, string> consumer, List<PendingFetchData> queued)
    {
        var claims = (ConcurrentDictionary<TopicPartition, long>)typeof(KafkaConsumer<string, string>)
            .GetField("_queuedFetchErrorPositions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(consumer)!;
        foreach (KeyValuePair<TopicPartition, long> claim in claims)
        {
            if (!queued.Exists(p => p.TopicPartition == claim.Key && p.ClaimedErrorPosition == claim.Value))
            {
                return $"the claim {claim.Key}@{claim.Value} is held by no queued error";
            }
        }

        var positions = new HashSet<(TopicPartition, long)>();
        foreach (PendingFetchData pending in queued)
        {
            if (pending.ClaimedErrorPosition != PendingFetchData.NoErrorClaim
                && !positions.Add((pending.TopicPartition, pending.ClaimedErrorPosition)))
            {
                return $"two queued errors at {pending.TopicPartition}@{pending.ClaimedErrorPosition}";
            }
        }

        return null;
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

    /// <summary>
    /// A scheduled refresh registers its topic synchronously, and the harness parks its metadata
    /// connection, so an unregistered topic means no refresh was scheduled.
    /// </summary>
    private static async Task AssertNoLeaderRefreshScheduledAsync(KafkaConsumer<string, string> consumer)
    {
        var pending = (ConcurrentDictionary<string, Task>)(typeof(KafkaConsumer<string, string>)
            .GetField("_pendingLeaderRefreshTasks", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingLeaderRefreshTasks field not found"))
            .GetValue(consumer)!;
        await Assert.That(pending.ContainsKey(Topic)).IsFalse();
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
