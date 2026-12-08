using System.Collections.Concurrent;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// The timestamp in the metadata of a produced record is the one that the topic stores (#4652).
/// </summary>
public sealed class RecordMetadataTimestampTests : ScriptedProduceResponseFixture
{
    private const string Topic = "metadata-timestamp";
    private const long AppendTimeMs = 1_790_000_000_000;

    // Records 1 and 4 have a delivery handler, record 2 has no observer, and the rest are awaited.
    // Records 4 and 5 share a timestamp, and record 3 is older than the records before it.
    private static readonly long[] s_timestamps = [1_000, 2_000, 3_000, 500, 4_000, 4_000];

    [Test]
    [Timeout(30_000)]
    [Arguments(Acks.All, -1L)]
    [Arguments(Acks.All, AppendTimeMs)]
    [Arguments(Acks.None, -1L)]
    public async Task DeliveredBatch_ReportsStoredTimestamps(
        Acks acks, long logAppendTimeMs, CancellationToken cancellationToken)
    {
        const long BaseOffset = 70;
        var response = new ProduceResponse
        {
            TopicCount = 1,
            Responses =
            [
                new ProduceResponseTopicData
                {
                    Name = Topic,
                    PartitionCount = 1,
                    PartitionResponses =
                    [
                        new ProduceResponsePartitionData
                        {
                            Index = 0,
                            ErrorCode = ErrorCode.None,
                            BaseOffset = BaseOffset,
                            LogAppendTimeMs = logAppendTimeMs
                        }
                    ]
                }
            ]
        };
        IKafkaConnection connection;
        if (acks == Acks.None)
        {
            connection = Substitute.For<IKafkaConnection>();
            connection.IsConnected.Returns(true);
            connection.BrokerId.Returns(1);
            connection.SendFireAndForgetWithCallerTimeoutAsync<ProduceRequest, ProduceResponse>(
                    Arg.Any<ProduceRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.CompletedTask);
        }
        else
        {
            connection = new TestKafkaConnection
            {
                SendProducePipelinedAfterWrite = () =>
                    new ValueTask<Task<ProduceResponse>>(Task.FromResult(response))
            };
        }

        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        connectionPool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            Acks = acks,
            EnableIdempotence = false,
            LingerMs = 0
        };
        var accumulator = new RecordAccumulator(options);
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new ConcurrentQueue<(long Offset, long TimestampMs)>();
        int acknowledgedCount = 0;
        var allAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            connectionPool, options, accumulator,
            onAcknowledgement: (_, offset, timestamp, count, _) =>
            {
                for (int i = 0; i < count; i++)
                {
                    acknowledged.Enqueue((offset < 0 ? -1 : offset + i, timestamp.ToUnixTimeMilliseconds()));
                }

                if (Interlocked.Add(ref acknowledgedCount, count) == s_timestamps.Length)
                {
                    allAcknowledged.TrySetResult();
                }
            });

        try
        {
            (ReadyBatch batch, ValueTask<RecordMetadata>?[] awaited, RecordMetadata[] handled) =
                CreateBatch(options, sourcePool);
            batch.TrySetMemoryReleased();
            batch.MarkPreSerialized();
            sender.Enqueue(batch);
            await allAcknowledged.Task.WaitAsync(cancellationToken);

            var expected = new (long Offset, long TimestampMs)[s_timestamps.Length];
            for (int i = 0; i < expected.Length; i++)
            {
                expected[i] = (
                    acks == Acks.None ? -1 : BaseOffset + i,
                    logAppendTimeMs > 0 ? logAppendTimeMs : s_timestamps[i]);
            }

            foreach (int i in (int[])[0, 3, 5])
            {
                RecordMetadata metadata = await awaited[i]!.Value;
                await Assert.That((metadata.Offset, metadata.Timestamp.ToUnixTimeMilliseconds())).IsEqualTo(expected[i]);
            }

            foreach (int i in (int[])[1, 4])
            {
                await Assert.That((handled[i].Offset, handled[i].Timestamp.ToUnixTimeMilliseconds())).IsEqualTo(expected[i]);
            }

            // Interceptors get the metadata of every record, also without a caller or handler (#4666).
            await Assert.That(acknowledged).IsEquivalentTo(expected, CollectionOrdering.Matching);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await sourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// A purge reports the records to the interceptors, so a response that arrives later does not (#4668).
    /// </summary>
    [Test]
    [Timeout(30_000)]
    [Arguments(ErrorCode.None)]
    [Arguments(ErrorCode.InvalidRecord)]
    public async Task PurgedBatch_LaterResponse_ReportsOnlyThePurge(
        ErrorCode responseError, CancellationToken cancellationToken)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            Acks = Acks.All,
            EnableIdempotence = false,
            LingerMs = 0
        };
        var accumulator = new RecordAccumulator(options);
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var purged = new ProduceException(ProduceErrorKind.Purged, "purged");
        int purgedCount = 0;
        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
            {
                // The purge wins while the request is in flight, then the broker responds.
                purgedCount = accumulator.Purge(PurgeOptions.InFlight, purged);
                return new ValueTask<Task<ProduceResponse>>(Task.FromResult(new ProduceResponse
                {
                    TopicCount = 1,
                    Responses =
                    [
                        new ProduceResponseTopicData
                        {
                            Name = Topic,
                            PartitionCount = 1,
                            PartitionResponses =
                            [
                                new ProduceResponsePartitionData
                                {
                                    Index = 0,
                                    ErrorCode = responseError,
                                    BaseOffset = responseError == ErrorCode.None ? 70 : -1,
                                    LogAppendTimeMs = AppendTimeMs
                                }
                            ]
                        }
                    ]
                }));
            }
        };
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        connectionPool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        var acknowledged = new ConcurrentQueue<(long Offset, int Count, Exception? Exception)>();

        void OnAcknowledgement(
            TopicPartition partition, long offset, DateTimeOffset timestamp, int count, Exception? exception)
        {
            acknowledged.Enqueue((offset, count, exception));
        }

        accumulator.OnRecordsFailed = OnAcknowledgement;
        BrokerSender sender = CreateSender(
            connectionPool, options, accumulator, onAcknowledgement: OnAcknowledgement);

        try
        {
            PooledValueTaskSource<RecordMetadata> source = sourcePool.Rent();
            ValueTask<RecordMetadata> produce = source.Task;
            await accumulator.AppendAsync(
                Topic, partition: 0, timestamp: 1_000, PooledMemory.Null, PooledMemory.Null,
                headers: null, headerCount: 0, source, callback: null, cancellationToken);
            await accumulator.ExpireLingerAsync(cancellationToken);
            await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? batch)).IsTrue();
            sender.Enqueue(batch!);

            await Assert.That(async () => await produce).Throws<ProduceException>();

            // The sender returns the batch once it has processed the response.
            await TestWait.UntilAsync(
                () => batch!.IsReturnedToPool, cancellationToken, TimeSpan.FromMilliseconds(1));
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await sourcePool.DisposeAsync();
        }

        await Assert.That(purgedCount).IsEqualTo(1);
        await Assert.That(acknowledged).IsEquivalentTo([(-1L, 1, (Exception?)purged)]);
    }

    [Test]
    [Timeout(30_000)]
    [Arguments(false, ErrorCode.None)]
    [Arguments(false, ErrorCode.InvalidRecord)]
    [Arguments(true, ErrorCode.None)]
    [Arguments(true, ErrorCode.InvalidRecord)]
    public async Task FiredRecords_AreReportedOnce(
        bool withAwaitedRecord, ErrorCode responseError, CancellationToken cancellationToken)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            Acks = Acks.All,
            EnableIdempotence = false,
            LingerMs = 0
        };
        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
                new ValueTask<Task<ProduceResponse>>(Task.FromResult(new ProduceResponse
                {
                    TopicCount = 1,
                    Responses =
                    [
                        new ProduceResponseTopicData
                        {
                            Name = Topic,
                            PartitionCount = 1,
                            PartitionResponses =
                            [
                                new ProduceResponsePartitionData
                                {
                                    Index = 0,
                                    ErrorCode = responseError,
                                    BaseOffset = responseError == ErrorCode.None ? 70 : -1,
                                    LogAppendTimeMs = -1
                                }
                            ]
                        }
                    ]
                }))
        };
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        connectionPool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        var accumulator = new RecordAccumulator(options);
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new ConcurrentQueue<(long Offset, Exception? Exception)>();
        var allAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            connectionPool, options, accumulator,
            onAcknowledgement: (_, offset, _, count, exception) =>
            {
                for (int i = 0; i < count; i++)
                {
                    acknowledged.Enqueue((offset < 0 ? -1 : offset + i, exception));
                }

                if (acknowledged.Count >= 3)
                {
                    allAcknowledged.TrySetResult();
                }
            });
        ValueTask<RecordMetadata> awaited = default;
        try
        {
            var building = new PartitionBatch(new TopicPartition(Topic, 0), options);
            PooledValueTaskSource<RecordMetadata>? source = null;
            if (withAwaitedRecord)
            {
                source = sourcePool.Rent();
                awaited = source.Task;
            }

            Append(building, timestampMs: 1_000, source: null, handler: null);
            Append(building, timestampMs: 2_000, source, handler: null);
            Append(building, timestampMs: 3_000, source: null, handler: null);
            ReadyBatch batch = building.Complete()!;
            batch.TrySetMemoryReleased();
            batch.MarkPreSerialized();
            sender.Enqueue(batch);
            await allAcknowledged.Task.WaitAsync(cancellationToken);

            if (withAwaitedRecord && responseError == ErrorCode.None)
            {
                await Assert.That((await awaited).Offset).IsEqualTo(71);
            }
            else if (withAwaitedRecord)
            {
                KafkaException? failure = await Assert.That(async () => await awaited).Throws<KafkaException>();
                await Assert.That(acknowledged.All(report => ReferenceEquals(report.Exception, failure))).IsTrue();
            }
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await sourcePool.DisposeAsync();
        }

        long[] expectedOffsets = responseError == ErrorCode.None ? [70, 71, 72] : [-1, -1, -1];
        await Assert.That(acknowledged.Select(static report => report.Offset))
            .IsEquivalentTo(expectedOffsets, CollectionOrdering.Matching);
        await Assert.That(acknowledged.All(report => report.Exception is null == (responseError == ErrorCode.None)))
            .IsTrue();
    }

    [Test]
    [Arguments(BufferMemoryAllocationStrategy.Full)]
    [Arguments(BufferMemoryAllocationStrategy.Incremental)]
    public async Task TryCompleteSend_CopiesTimestampsFromEncodedRecords(BufferMemoryAllocationStrategy strategy)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 4096,
            BufferMemoryAllocationStrategy = strategy
        };
        long[] expected = [5_000, long.MaxValue, -1, .. Enumerable.Range(0, 60).Select(static i => 5_000L - (i * 100))];
        var building = new PartitionBatch(new TopicPartition(Topic, 0), options);
        foreach (long timestampMs in expected)
        {
            Append(building, timestampMs, source: null, handler: null);
        }

        ReadyBatch batch = building.Complete()!;
        batch.TrySetMemoryReleased();
        long[] timestamps = new long[expected.Length];

        await Assert.That(batch.TryCompleteSend(baseOffset: 70, timestamp: null, timestamps)).IsTrue();
        await Assert.That(timestamps).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task TryCompleteSend_BatchAlreadyFailed_CopiesNothing()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"], BatchSize = 4096 };
        var batch = new PartitionBatch(new TopicPartition(Topic, 0), options);
        Append(batch, timestampMs: 1_000, source: null, handler: null);
        ReadyBatch ready = batch.Complete()!;
        ready.TrySetMemoryReleased();
        ready.Fail(new ProduceException(ProduceErrorKind.Purged, "purged"));
        long[] timestamps = new long[1];

        await Assert.That(ready.TryCompleteSend(baseOffset: 70, timestamp: null, timestamps)).IsFalse();
        await Assert.That(timestamps[0]).IsEqualTo(0);
    }

    [Test]
    [Arguments(1_796_684_000_259_000L, 253_402_300_799_999L)]
    [Arguments(long.MaxValue, 253_402_300_799_999L)]
    [Arguments(long.MinValue, -62_135_596_800_000L)]
    public async Task CompleteSend_TimestampOutsideDateTimeOffsetRange_ClampsAndCompletesEveryRecord(
        long timestampMs, long expectedMs)
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"], BatchSize = 4096 };
        var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var batch = new PartitionBatch(new TopicPartition(Topic, 0), options);
        PooledValueTaskSource<RecordMetadata> second = sourcePool.Rent();
        ValueTask<RecordMetadata> secondTask = second.Task;
        RecordMetadata handled = default;
        Append(batch, timestampMs, null, (metadata, _) => handled = metadata);
        Append(batch, timestampMs, second, null);

        ReadyBatch ready = batch.Complete()!;
        ready.TrySetMemoryReleased();
        ready.CompleteSend(baseOffset: 0, timestamp: null);

        await Assert.That(handled.Timestamp.ToUnixTimeMilliseconds()).IsEqualTo(expectedMs);
        await Assert.That((await secondTask).Timestamp.ToUnixTimeMilliseconds()).IsEqualTo(expectedMs);
        await sourcePool.DisposeAsync();
    }

    private static (ReadyBatch Batch, ValueTask<RecordMetadata>?[] Awaited, RecordMetadata[] Handled) CreateBatch(
        ProducerOptions options, ValueTaskSourcePool<RecordMetadata> sourcePool)
    {
        var batch = new PartitionBatch(new TopicPartition(Topic, 0), options);
        var awaited = new ValueTask<RecordMetadata>?[s_timestamps.Length];
        var handled = new RecordMetadata[s_timestamps.Length];
        for (int i = 0; i < s_timestamps.Length; i++)
        {
            int index = i;
            PooledValueTaskSource<RecordMetadata>? source = null;
            Action<RecordMetadata, Exception?>? handler = null;
            if (i is 1 or 4)
            {
                handler = (metadata, _) => handled[index] = metadata;
            }
            else if (i != 2)
            {
                source = sourcePool.Rent();
                awaited[i] = source.Task;
            }

            Append(batch, s_timestamps[i], source, handler);
        }

        return (batch.Complete()!, awaited, handled);
    }

    private static void Append(
        PartitionBatch batch,
        long timestampMs,
        PooledValueTaskSource<RecordMetadata>? source,
        Action<RecordMetadata, Exception?>? handler)
    {
        if (!batch.TryAppendFromSpans(
                timestampMs, default, keyIsNull: true, "value"u8, valueIsNull: false,
                headers: null, headerCount: 0, source, handler, estimatedSize: 64).Success)
        {
            throw new InvalidOperationException("Test record did not fit.");
        }
    }
}
