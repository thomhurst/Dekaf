using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Tests for the ConsumeAsync error recovery logic introduced in PR #640.
/// Verifies that a faulted PendingFetchData does not terminate the iterator,
/// positions are retained correctly, OperationCanceledException propagates,
/// and LogRecordParsingError is invoked with correct context.
///
/// These tests use reflection to inject PendingFetchData directly into the
/// consumer's _pendingFetches queue, bypassing the network layer. This is
/// necessary because KafkaConsumer has many internal dependencies that make
/// pure unit testing of ConsumeAsync impractical without this approach.
/// </summary>
public sealed class ConsumeAsyncRecoveryTests
{
    private const string Topic = "test-topic";
    private const int Partition = 0;

    [Test]
    public async Task ConsumeAsync_PendingProtocolError_ThrowsTypedConsumeExceptionOnce()
    {
        var parseError = new MalformedProtocolDataException("malformed record batch");
        var pending = PendingFetchData.CreateError(
            Topic,
            Partition,
            new ConsumeException($"Failed to parse record batch for {Topic}-{Partition}", parseError));
        var goodFetch = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateBatch(100, CreateRecord(0, "next", "value"))]);
        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, pending, goodFetch);

        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync())
            {
            }
        }).Throws<ConsumeException>().WithMessageContaining($"{Topic}-{Partition}");
        await Assert.That(GetPendingFetchCount(consumer)).IsEqualTo(1);

        ConsumeResult<string, string>? recovered = null;
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync())
        {
            recovered = result;
            break;
        }

        await Assert.That(recovered).IsNotNull();
        await Assert.That(recovered!.Value.Key).IsEqualTo("next");
    }

    [Test]
    public async Task ConsumeOne_PendingProtocolError_RemovesErrorBeforeNextPoll()
    {
        var pending = PendingFetchData.CreateError(
            Topic,
            Partition,
            new ConsumeException($"Failed to parse record batch for {Topic}-{Partition}"));
        var goodFetch = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateBatch(100, CreateRecord(0, "next", "value"))]);
        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, pending, goodFetch);
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("TryConsumeOneFromPendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("TryConsumeOneFromPendingFetches method not found.");

        Exception? error = null;
        try
        {
            method.Invoke(consumer, [null]);
        }
        catch (TargetInvocationException exception)
        {
            error = exception.InnerException;
        }

        await Assert.That(GetPendingFetchCount(consumer)).IsEqualTo(1);

        object?[] arguments = new object?[] { null };
        bool consumed = (bool)method.Invoke(consumer, arguments)!;
        var result = (ConsumeResult<string, string>)arguments[0]!;

        await Assert.That(error).IsTypeOf<ConsumeException>();
        await Assert.That(consumed).IsTrue();
        await Assert.That(result.Key).IsEqualTo("next");
    }

    [Test]
    public async Task ConsumeAsync_DeserializerInvalidatesRecordStorage_RecordSnapshotRemainsValid()
    {
        Record record = CreateRecord(0, "original-key", "original-value");
        var records = new SingleRecordList(record);
        var fetch = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateBatch(0, records)]);
        // Invalidate the fallback record storage without returning the fetch to its shared pool
        // while ConsumeAsync still owns it.
        var keyDeserializer = new CallbackStringDeserializer(
            () => ClearFallbackCurrentRecord(fetch));
        KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetchesCore(
            loggerFactory: null,
            Topic,
            Partition,
            OffsetCommitMode.Manual,
            keyDeserializer,
            Serializers.String,
            fetch);

        await using (consumer)
        {
            ConsumeResult<string, string>? consumed = null;
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync())
            {
                consumed = result;
                break;
            }

            await Assert.That(consumed).IsNotNull();
            await Assert.That(consumed!.Value.Key).IsEqualTo("original-key");
            await Assert.That(consumed.Value.Value).IsEqualTo("original-value");
        }
    }

    [Test]
    public async Task ConsumeAsync_DeserializerSeeks_DefersFetchDisposal()
    {
        var memoryOwner = new TrackingPooledMemory();
        var fetch = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateBatch(0, CreateRecord(0, "original-key", "original-value"))],
            memoryOwner: memoryOwner);
        using var cancellation = new CancellationTokenSource();
        KafkaConsumer<string, string>? consumer = null;
        var keyDeserializer = new CallbackStringDeserializer(
            () => consumer!.Seek(new TopicPartitionOffset(Topic, Partition, 0)));
        int disposeCountDuringValueDeserialization = -1;
        var valueDeserializer = new CallbackStringDeserializer(() =>
        {
            disposeCountDuringValueDeserialization = memoryOwner.DisposeCount;
            cancellation.Cancel();
        });
        consumer = CreateConsumerWithPendingFetchesCore(
            loggerFactory: null,
            Topic,
            Partition,
            OffsetCommitMode.Manual,
            keyDeserializer,
            valueDeserializer,
            fetch);

        await using (consumer)
        {
            int yielded = 0;
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cancellation.Token))
            {
                yielded++;
            }

            await Assert.That(yielded).IsEqualTo(0);
            await Assert.That(disposeCountDuringValueDeserialization).IsEqualTo(0);
            await Assert.That(memoryOwner.DisposeCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ConsumeAsync_DeserializerSeeksThenThrows_PreservesRequestedOffset()
    {
        var fetch = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateBatch(0, CreateRecord(0, "original-key", "original-value"))]);
        KafkaConsumer<string, string>? consumer = null;
        var keyDeserializer = new CallbackStringDeserializer(() =>
        {
            consumer!.Seek(new TopicPartitionOffset(Topic, Partition, 7));
            throw new InvalidOperationException("Expected deserializer failure.");
        });
        consumer = CreateConsumerWithPendingFetchesCore(
            loggerFactory: null,
            Topic,
            Partition,
            OffsetCommitMode.Manual,
            keyDeserializer,
            Serializers.String,
            fetch);

        await using (consumer)
        {
            await Assert.That(async () =>
            {
                await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync())
                {
                }
            }).Throws<RecordDeserializationException>();
            await Assert.That(consumer.GetPosition(new TopicPartition(Topic, Partition))).IsEqualTo(7);
        }
    }

    private static void ClearFallbackCurrentRecord(PendingFetchData fetch)
    {
        FieldInfo field = typeof(PendingFetchData).GetField(
            "_fallbackCurrentRecord",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fallbackCurrentRecord field not found.");
        field.SetValue(fetch, default(Record));
    }

    private static int GetPendingFetchCount(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>)
            .GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingFetches field not found.");
        return ((Queue<PendingFetchData>)field.GetValue(consumer)!).Count;
    }

    /// <summary>
    /// Creates a KafkaConsumer with minimal configuration, sets internal state
    /// via reflection so ConsumeAsync can iterate pre-loaded pending fetches
    /// without hitting the network.
    /// </summary>
    private static KafkaConsumer<string, string> CreateConsumerWithPendingFetchesCore(
        ILoggerFactory? loggerFactory,
        string topic,
        int partition,
        OffsetCommitMode offsetCommitMode,
        IDeserializer<string> keyDeserializer,
        IDeserializer<string> valueDeserializer,
        params PendingFetchData[] fetches)
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            OffsetCommitMode = offsetCommitMode,
            QueuedMinMessages = 1 // Disable prefetching
        };

        var consumer = new KafkaConsumer<string, string>(
            options,
            keyDeserializer,
            valueDeserializer,
            loggerFactory);

        // Use Assign to set the assignment (no coordinator needed)
        consumer.Assign(new TopicPartition(topic, partition));

        // Set _initialized = true via reflection (normally set by InitializeAsync)
        FieldInfo initializedField = typeof(KafkaConsumer<string, string>)
            .GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_initialized field not found — was it renamed?");
        initializedField.SetValue(consumer, true);

        // Pre-populate _fetchPositions so EnsureAssignmentAsync skips network calls
        FieldInfo fetchPositionsField = typeof(KafkaConsumer<string, string>)
            .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fetchPositions field not found — was it renamed?");
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)fetchPositionsField.GetValue(consumer)!;
        fetchPositions[new TopicPartition(topic, partition)] = 0;

        // Inject PendingFetchData into _pendingFetches queue
        FieldInfo pendingFetchesField = typeof(KafkaConsumer<string, string>)
            .GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingFetches field not found — was it renamed?");
        var pendingFetches = (Queue<PendingFetchData>)pendingFetchesField.GetValue(consumer)!;

        foreach (PendingFetchData fetch in fetches)
        {
            pendingFetches.Enqueue(fetch);
        }

        return consumer;
    }

    private static KafkaConsumer<string, string> CreateConsumerWithPendingFetches(
        ILoggerFactory? loggerFactory,
        string topic,
        int partition,
        params PendingFetchData[] fetches)
    {
        return CreateConsumerWithPendingFetchesCore(
            loggerFactory,
            topic,
            partition,
            OffsetCommitMode.Manual,
            Serializers.String,
            Serializers.String,
            fetches);
    }

    private static KafkaConsumer<string, string> CreateConsumerWithPendingFetches(
        ILoggerFactory? loggerFactory,
        params PendingFetchData[] fetches)
    {
        return CreateConsumerWithPendingFetches(loggerFactory, Topic, Partition, fetches);
    }

    private static KafkaConsumer<string, string> CreateConsumerWithPendingFetches(
        OffsetCommitMode offsetCommitMode,
        params PendingFetchData[] fetches)
    {
        return CreateConsumerWithPendingFetchesCore(
            null,
            Topic,
            Partition,
            offsetCommitMode,
            Serializers.String,
            Serializers.String,
            fetches);
    }

    private static ConcurrentDictionary<TopicPartition, long> GetPositions(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo positionsField = typeof(KafkaConsumer<string, string>)
            .GetField("_positions", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_positions field not found - was it renamed?");

        return (ConcurrentDictionary<TopicPartition, long>)positionsField.GetValue(consumer)!;
    }

    /// <summary>
    /// Creates a valid RecordBatch with the specified records.
    /// </summary>
    private static RecordBatch CreateBatch(long baseOffset, params Record[] records)
    {
        return CreateBatch(baseOffset, (IReadOnlyList<Record>)records);
    }

    private static RecordBatch CreateBatch(long baseOffset, IReadOnlyList<Record> records)
    {
        return new RecordBatch
        {
            BaseOffset = baseOffset,
            BaseTimestamp = 1700000000000L,
            Attributes = 0,
            Records = records
        };
    }

    /// <summary>
    /// Creates a valid Record with a simple string key and value.
    /// </summary>
    private static Record CreateRecord(int offsetDelta, string key, string value)
    {
        return new Record
        {
            OffsetDelta = offsetDelta,
            TimestampDelta = 0,
            Key = Encoding.UTF8.GetBytes(key),
            IsKeyNull = false,
            Value = Encoding.UTF8.GetBytes(value),
            IsValueNull = false,
            Headers = null,
            HeaderCount = 0
        };
    }

    /// <summary>
    /// Creates a PendingFetchData with a batch that throws at a specific record index,
    /// simulating a corrupted fetch that fails mid-iteration.
    /// </summary>
    private static PendingFetchData CreateFaultingFetch(
        long baseOffset,
        int goodRecordCount,
        int faultAtIndex)
    {
        var goodRecords = new Record[goodRecordCount];
        for (int i = 0; i < goodRecordCount; i++)
        {
            goodRecords[i] = CreateRecord(i, $"key-{i}", $"value-{i}");
        }

        var batch = new RecordBatch
        {
            BaseOffset = baseOffset,
            BaseTimestamp = 1700000000000L,
            Attributes = 0,
            Records = new ThrowingRecordList(goodRecords, faultAtIndex)
        };

        return PendingFetchData.Create(Topic, Partition, [batch]);
    }

    /// <summary>
    /// Creates a PendingFetchData whose MoveNext succeeds but then record access throws
    /// OperationCanceledException, simulating cancellation during record parsing.
    /// </summary>
    private static PendingFetchData CreateCancellationFaultingFetch(long baseOffset)
    {
        var batch = new RecordBatch
        {
            BaseOffset = baseOffset,
            BaseTimestamp = 1700000000000L,
            Attributes = 0,
            Records = new CancellationThrowingRecordList()
        };

        return PendingFetchData.Create(Topic, Partition, [batch]);
    }

    #region Test 1: Consumer continues after a faulted fetch

    [Test]
    public async Task ConsumeAsync_FaultedFetch_ContinuesWithNextPendingFetch()
    {
        // Arrange: first fetch faults immediately (at record 0), second fetch has 2 valid records
        PendingFetchData faultingFetch = CreateFaultingFetch(baseOffset: 0, goodRecordCount: 0, faultAtIndex: 0);
        var goodFetch = PendingFetchData.Create(Topic, Partition,
            [CreateBatch(100, CreateRecord(0, "k1", "v1"), CreateRecord(1, "k2", "v2"))]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, faultingFetch, goodFetch);

        using var cts = new CancellationTokenSource();
        var results = new List<ConsumeResult<string, string>>();

        // Act: iterate ConsumeAsync, collect results, cancel after getting records
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            results.Add(result);
            if (results.Count >= 2)
            {
                cts.Cancel();
                break;
            }
        }

        // Assert: the faulted fetch was skipped, both records from the good fetch were yielded
        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[0].Key).IsEqualTo("k1");
        await Assert.That(results[1].Key).IsEqualTo("k2");
    }

    [Test]
    public async Task ConsumeAsync_FaultedFetchAfterSomeRecords_ContinuesWithNextFetch()
    {
        // Arrange: first fetch yields 2 records then faults at record 2, second fetch has 1 record
        PendingFetchData faultingFetch = CreateFaultingFetch(baseOffset: 0, goodRecordCount: 2, faultAtIndex: 2);
        var goodFetch = PendingFetchData.Create(Topic, Partition,
            [CreateBatch(100, CreateRecord(0, "k-after", "v-after"))]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, faultingFetch, goodFetch);

        using var cts = new CancellationTokenSource();
        var results = new List<ConsumeResult<string, string>>();

        // Act
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            results.Add(result);
            if (results.Count >= 3)
            {
                cts.Cancel();
                break;
            }
        }

        // Assert: 2 from faulted fetch + 1 from good fetch
        await Assert.That(results.Count).IsEqualTo(3);
        await Assert.That(results[0].Key).IsEqualTo("key-0");
        await Assert.That(results[1].Key).IsEqualTo("key-1");
        await Assert.That(results[2].Key).IsEqualTo("k-after");
    }

    #endregion

    #region Test 1b: Consumer recovers from malformed varint (MalformedProtocolDataException)

    [Test]
    public async Task ConsumeAsync_MalformedProtocolDataException_ContinuesWithNextFetch()
    {
        // Arrange: first fetch throws MalformedProtocolDataException (malformed varint),
        // second fetch has valid records. The consumer should recover.
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1700000000000L,
            Attributes = 0,
            Records = new MalformedProtocolDataThrowingRecordList()
        };
        var faultingFetch = PendingFetchData.Create(Topic, Partition, [batch]);
        var goodFetch = PendingFetchData.Create(Topic, Partition,
            [CreateBatch(100, CreateRecord(0, "k1", "v1"), CreateRecord(1, "k2", "v2"))]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, faultingFetch, goodFetch);

        using var cts = new CancellationTokenSource();
        var results = new List<ConsumeResult<string, string>>();

        // Act
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            results.Add(result);
            if (results.Count >= 2)
            {
                cts.Cancel();
                break;
            }
        }

        // Assert: the faulted fetch was skipped, both records from the good fetch were yielded
        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[0].Key).IsEqualTo("k1");
        await Assert.That(results[1].Key).IsEqualTo("k2");
    }

    #endregion

    #region Test 2: _positions retains last good offset

    [Test]
    public async Task ConsumeAsync_FaultedFetchAtRecordN_PositionIsNPlusOne()
    {
        // Arrange: fetch with baseOffset 10, 3 good records (offsets 10, 11, 12), faults at record 3
        PendingFetchData faultingFetch = CreateFaultingFetch(baseOffset: 10, goodRecordCount: 3, faultAtIndex: 3);
        // Need a second fetch to keep the loop alive so we can read position
        var goodFetch = PendingFetchData.Create(Topic, Partition,
            [CreateBatch(100, CreateRecord(0, "k", "v"))]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, faultingFetch, goodFetch);

        using var cts = new CancellationTokenSource();
        var results = new List<ConsumeResult<string, string>>();

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            results.Add(result);
            // After getting record from the good fetch, we know fault recovery happened
            if (results.Count >= 4)
            {
                cts.Cancel();
                break;
            }
        }

        // Assert: position should be last good offset + 1 from the faulted fetch
        // Records at offsets 10, 11, 12 were consumed, then fault at record 3.
        // The good fetch then yields offset 100, updating position to 101.
        // But we want to verify the position was correctly set during the faulted fetch.
        // After all records: position should reflect the latest consumed (100 + 1 = 101)
        var tp = new TopicPartition(Topic, Partition);
        long? position = consumer.GetPosition(tp);
        await Assert.That(position).IsEqualTo(101L);

        // Also verify the 3 records from the faulted fetch were yielded
        await Assert.That(results[0].Offset).IsEqualTo(10L);
        await Assert.That(results[1].Offset).IsEqualTo(11L);
        await Assert.That(results[2].Offset).IsEqualTo(12L);
    }

    [Test]
    public async Task ConsumeAsync_FaultedFetchAtFirstRecord_PositionNotUpdated()
    {
        // Arrange: fault at the very first record — no position update should occur from this fetch
        PendingFetchData faultingFetch = CreateFaultingFetch(baseOffset: 0, goodRecordCount: 0, faultAtIndex: 0);
        var goodFetch = PendingFetchData.Create(Topic, Partition,
            [CreateBatch(50, CreateRecord(0, "k", "v"))]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, faultingFetch, goodFetch);

        using var cts = new CancellationTokenSource();
        var results = new List<ConsumeResult<string, string>>();

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            results.Add(result);
            if (results.Count >= 1)
            {
                cts.Cancel();
                break;
            }
        }

        // Assert: position should be from the good fetch (50 + 1 = 51)
        var tp = new TopicPartition(Topic, Partition);
        long? position = consumer.GetPosition(tp);
        await Assert.That(position).IsEqualTo(51L);
    }

    [Test]
    public async Task GetPosition_AfterPartialBatchConsumed_ReflectsLastYieldedOffset()
    {
        // Arrange: a single fetch with 5 records at offsets 20..24.
        // We consume 3 of the 5 and then check GetPosition mid-batch.
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "1"),
                CreateRecord(1, "b", "2"),
                CreateRecord(2, "c", "3"),
                CreateRecord(3, "d", "4"),
                CreateRecord(4, "e", "5"))
        ]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, fetch);

        using var cts = new CancellationTokenSource();
        var results = new List<ConsumeResult<string, string>>();
        var tp = new TopicPartition(Topic, Partition);

        // Act: consume exactly 3 records, checking position after each yield
        long? positionAfterFirst = null;
        long? positionAfterSecond = null;
        long? positionAfterThird = null;

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            results.Add(result);

            switch (results.Count)
            {
                case 1:
                    positionAfterFirst = consumer.GetPosition(tp);
                    break;
                case 2:
                    positionAfterSecond = consumer.GetPosition(tp);
                    break;
                case 3:
                    positionAfterThird = consumer.GetPosition(tp);
                    cts.Cancel();
                    break;
            }

            if (cts.IsCancellationRequested)
            {
                break;
            }
        }

        // Assert: each position = last yielded offset + 1
        // After offset 20 -> position 21, after 21 -> 22, after 22 -> 23
        await Assert.That(positionAfterFirst).IsEqualTo(21L);
        await Assert.That(positionAfterSecond).IsEqualTo(22L);
        await Assert.That(positionAfterThird).IsEqualTo(23L);

        // Verify the records themselves
        await Assert.That(results.Count).IsEqualTo(3);
        await Assert.That(results[0].Offset).IsEqualTo(20L);
        await Assert.That(results[1].Offset).IsEqualTo(21L);
        await Assert.That(results[2].Offset).IsEqualTo(22L);
    }

    [Test]
    public async Task ConsumeAsync_AutoCommit_ReusesActivePositionPublicationWithinFetch()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "1"),
                CreateRecord(1, "b", "2"),
                CreateRecord(2, "c", "3"))
        ]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(OffsetCommitMode.Auto, fetch);

        using var cts = new CancellationTokenSource();
        FieldInfo versionField = typeof(KafkaConsumer<string, string>).GetField(
            "_activeConsumedPositionVersion",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_activeConsumedPositionVersion field not found.");
        int consumed = 0;
        int activeVersion = 0;
        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
        {
            if (++consumed == 3)
            {
                activeVersion = (int)versionField.GetValue(consumer)!;
                cts.Cancel();
                break;
            }
        }

        await Assert.That(activeVersion).IsEqualTo(2);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, Partition))).IsEqualTo(23L);
    }

    [Test]
    public async Task ConsumeAsync_ManualCommit_DoesNotFlushPositionDictionaryPerRecord()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "1"),
                CreateRecord(1, "b", "2"))
        ]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, fetch);

        using var cts = new CancellationTokenSource();
        var tp = new TopicPartition(Topic, Partition);
        ConcurrentDictionary<TopicPartition, long> positions = GetPositions(consumer);

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That(result.Offset).IsEqualTo(20L);

            bool wroteCurrentRecordPosition = positions.TryGetValue(tp, out long position) && position == 21L;
            await Assert.That(wroteCurrentRecordPosition).IsFalse();

            cts.Cancel();
            break;
        }
    }

    [Test]
    public async Task ExplicitCommitStaging_AfterPartialBatchConsumed_FlushesCurrentPosition()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "1"),
                CreateRecord(1, "b", "2"))
        ]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, fetch);

        using var cts = new CancellationTokenSource();
        var tp = new TopicPartition(Topic, Partition);
        ConcurrentDictionary<TopicPartition, long> positions = GetPositions(consumer);

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That(result.Offset).IsEqualTo(20L);
            await Assert.That(positions.TryGetValue(tp, out long position) && position == 21L).IsFalse();

            consumer.StageExplicitCommitOffsetsForTesting();

            await Assert.That(positions[tp]).IsEqualTo(21L);

            cts.Cancel();
            break;
        }
    }

    #endregion

    #region Test 3: OperationCanceledException is not swallowed

    [Test]
    public async Task ConsumeAsync_OperationCanceledException_PropagatesOut()
    {
        // Arrange: a fetch that throws OperationCanceledException during record parsing
        PendingFetchData cancelFetch = CreateCancellationFaultingFetch(baseOffset: 0);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, cancelFetch);

        // Act & Assert: OperationCanceledException must propagate, not be caught and logged
        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync())
            {
                // Should not reach here — the exception should propagate
            }
        }).Throws<OperationCanceledException>();
    }

    #endregion

    #region Test 4: LogRecordParsingError is invoked with correct topic/partition

    [Test]
    public async Task ConsumeAsync_FaultedFetch_LogsErrorWithCorrectTopicPartition()
    {
        // Arrange: use a capturing logger to verify LogRecordParsingError is called
        var loggerFactory = new CapturingLoggerFactory();
        PendingFetchData faultingFetch = CreateFaultingFetch(baseOffset: 0, goodRecordCount: 0, faultAtIndex: 0);
        var goodFetch = PendingFetchData.Create(Topic, Partition,
            [CreateBatch(100, CreateRecord(0, "k", "v"))]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(loggerFactory, faultingFetch, goodFetch);

        using var cts = new CancellationTokenSource();

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
        {
            cts.Cancel();
            break;
        }

        // Assert: error log entry was written with correct topic and partition
        CapturingLogger logger = loggerFactory.GetLogger();
        var errorLogs = logger.Entries.Where(e => e.LogLevel == LogLevel.Error).ToList();
        await Assert.That(errorLogs.Count).IsGreaterThanOrEqualTo(1);

        LogEntry parsingErrorLog = errorLogs.First(e => e.Message.Contains("Record parsing error"));
        await Assert.That(parsingErrorLog.Message).Contains(Topic);
        await Assert.That(parsingErrorLog.Message).Contains(Partition.ToString());
        await Assert.That(parsingErrorLog.Exception).IsNotNull();
    }

    [Test]
    public async Task ConsumeAsync_FaultedFetchOnPartition5_LogsCorrectPartition()
    {
        // Arrange: use partition 5 to verify the partition index is logged correctly
        const int PartitionIndex = 5;
        var loggerFactory = new CapturingLoggerFactory();

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1700000000000L,
            Attributes = 0,
            Records = new ThrowingRecordList([], 0)
        };
        var faultingFetch = PendingFetchData.Create("orders", PartitionIndex, [batch]);
        var goodFetch = PendingFetchData.Create("orders", PartitionIndex,
            [CreateBatch(100, CreateRecord(0, "k", "v"))]);

        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(
            loggerFactory, "orders", PartitionIndex, faultingFetch, goodFetch);

        using var cts = new CancellationTokenSource();

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            cts.Cancel();
            break;
        }

        // Assert: log references "orders" and "5"
        CapturingLogger logger = loggerFactory.GetLogger();
        LogEntry errorLog = logger.Entries.First(e => e.LogLevel == LogLevel.Error && e.Message.Contains("Record parsing error"));
        await Assert.That(errorLog.Message).Contains("orders");
        await Assert.That(errorLog.Message).Contains("5");
    }

    #endregion

    #region Eager parse failure keeps the unread range (#4026)

    public enum EagerParseConsumeMode
    {
        ConsumeAsync,
        ConsumeOne,
        ConsumeBatchAsync,
        ConsumeRawBatchAsync,
    }

    [Test]
    [Arguments(EagerParseConsumeMode.ConsumeAsync)]
    [Arguments(EagerParseConsumeMode.ConsumeOne)]
    [Arguments(EagerParseConsumeMode.ConsumeBatchAsync)]
    [Arguments(EagerParseConsumeMode.ConsumeRawBatchAsync)]
    public async Task EagerParseFailure_RewindsPartitionAndDropsLaterFetches(EagerParseConsumeMode mode)
    {
        var tp = new TopicPartition(Topic, Partition);
        // Offsets 0..2 with an interior malformed record, published with fetch floor 0.
        var malformed = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateMalformedInteriorBatch(baseOffset: 0)],
            skipRecordsBelowOffset: 0);
        // Prefetch already advanced past the malformed fetch and queued the next one.
        var later = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateBatch(3, CreateRecord(0, "later", "value"))],
            skipRecordsBelowOffset: 3);
        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, malformed, later);
        GetFetchPositions(consumer)[tp] = 4;

        Exception? error = await ConsumeExpectingFailureAsync(consumer, mode);

        await Assert.That(error).IsTypeOf<ConsumeException>();
        // The later fetch of the same partition must not be delivered past the unread range.
        await Assert.That(GetPendingFetchCount(consumer)).IsEqualTo(0);
        await Assert.That(GetFetchPositions(consumer)[tp]).IsEqualTo(0L);
        await Assert.That(consumer.GetPosition(tp)).IsEqualTo(0L);
        await Assert.That(consumer.DirtyStoredOffsetsForTest.ContainsKey(tp)).IsFalse();
    }

    [Test]
    public async Task EagerParseFailure_RewindsToFetchFloorNotEarlierBatchRecords()
    {
        var tp = new TopicPartition(Topic, Partition);
        // A fetch positioned at offset 1 receives the whole batch starting at 0.
        var malformed = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateMalformedInteriorBatch(baseOffset: 0)],
            skipRecordsBelowOffset: 1);
        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, malformed);
        GetFetchPositions(consumer)[tp] = 3;

        Exception? error = await ConsumeExpectingFailureAsync(consumer, EagerParseConsumeMode.ConsumeAsync);

        await Assert.That(error).IsTypeOf<ConsumeException>();
        await Assert.That(GetFetchPositions(consumer)[tp]).IsEqualTo(1L);
        await Assert.That(consumer.GetPosition(tp)).IsEqualTo(1L);
    }

    [Test]
    public async Task PublishedRecordlessError_KeepsLaterFetchesAndFetchPosition()
    {
        var tp = new TopicPartition(Topic, Partition);
        // Prefetch publication raises the floor of every item, including response-level errors.
        var error = PendingFetchData.CreateError(
            Topic,
            Partition,
            new ConsumeException($"Failed to parse record batch for {Topic}-{Partition}"));
        error.RaiseStartOffset(0);
        var later = PendingFetchData.Create(
            Topic,
            Partition,
            [CreateBatch(3, CreateRecord(0, "later", "value"))],
            skipRecordsBelowOffset: 3);
        await using KafkaConsumer<string, string> consumer = CreateConsumerWithPendingFetches(null, error, later);
        GetFetchPositions(consumer)[tp] = 4;

        Exception? thrown = await ConsumeExpectingFailureAsync(consumer, EagerParseConsumeMode.ConsumeAsync);

        await Assert.That(thrown).IsTypeOf<ConsumeException>();
        // A recordless error never advanced the fetch position, so nothing is rewound or dropped.
        await Assert.That(GetPendingFetchCount(consumer)).IsEqualTo(1);
        await Assert.That(GetFetchPositions(consumer)[tp]).IsEqualTo(4L);
    }

    private static async Task<Exception?> ConsumeExpectingFailureAsync(
        KafkaConsumer<string, string> consumer,
        EagerParseConsumeMode mode)
    {
        try
        {
            switch (mode)
            {
                case EagerParseConsumeMode.ConsumeAsync:
                    await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync())
                    {
                    }

                    break;
                case EagerParseConsumeMode.ConsumeOne:
                    MethodInfo method = typeof(KafkaConsumer<string, string>)
                        .GetMethod("TryConsumeOneFromPendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)
                        ?? throw new InvalidOperationException("TryConsumeOneFromPendingFetches method not found.");
                    try
                    {
                        method.Invoke(consumer, [null]);
                    }
                    catch (TargetInvocationException exception)
                    {
                        return exception.InnerException;
                    }

                    break;
                case EagerParseConsumeMode.ConsumeBatchAsync:
                    await foreach (ConsumeBatch<string, string> _ in consumer.ConsumeBatchAsync())
                    {
                    }

                    break;
                case EagerParseConsumeMode.ConsumeRawBatchAsync:
                    await foreach (ConsumeRawBatch _ in consumer.ConsumeRawBatchAsync())
                    {
                    }

                    break;
            }
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }

    private static ConcurrentDictionary<TopicPartition, long> GetFetchPositions(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>)
            .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fetchPositions field not found.");
        return (ConcurrentDictionary<TopicPartition, long>)field.GetValue(consumer)!;
    }

    /// <summary>
    /// Serializes offsets baseOffset..baseOffset+2 and corrupts the length varint of the
    /// second record, so the batch header and first record parse but eager parsing fails.
    /// </summary>
    private static RecordBatch CreateMalformedInteriorBatch(long baseOffset)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var source = new RecordBatch
        {
            BaseOffset = baseOffset,
            BaseTimestamp = 1700000000000L,
            LastOffsetDelta = 2,
            Records =
            [
                CreateRecord(0, "k0", "v0"),
                CreateRecord(1, "k1", "v1"),
                CreateRecord(2, "k2", "v2"),
            ],
        })
        {
            source.Write(buffer);
        }

        byte[] bytes = buffer.WrittenSpan.ToArray();
        const int RecordsStart = 61;
        int position = RecordsStart;
        int firstRecordLength = ReadZigZagVarInt(bytes, ref position);
        bytes.AsSpan(position + firstRecordLength, 6).Fill(0x80);

        var reader = new KafkaProtocolReader(bytes);
        return RecordBatch.Read(ref reader);
    }

    private static int ReadZigZagVarInt(byte[] bytes, ref int position)
    {
        int raw = 0;
        int shift = 0;
        byte current;
        do
        {
            current = bytes[position++];
            raw |= (current & 0x7F) << shift;
            shift += 7;
        }
        while ((current & 0x80) != 0);

        return (int)((uint)raw >> 1) ^ -(raw & 1);
    }

    #endregion

    #region Test Helpers

    private sealed class CallbackStringDeserializer(Action callback) : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            callback();
            return Encoding.UTF8.GetString(data.Span);
        }
    }

    private sealed class TrackingPooledMemory : IPooledMemory
    {
        public int DisposeCount
        {
            get; private set;
        }
        public ReadOnlyMemory<byte> Memory => ReadOnlyMemory<byte>.Empty;

        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private sealed class SingleRecordList(Record record) : IReadOnlyList<Record>
    {
        public int Count => 1;

        public Record this[int index]
        {
            get
            {
                return index == 0
                    ? record
                    : throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public IEnumerator<Record> GetEnumerator()
        {
            yield return record;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    /// <summary>
    /// An IReadOnlyList&lt;Record&gt; that throws ArgumentOutOfRangeException when
    /// the item at the specified faultIndex is accessed. Simulates a truncated
    /// record batch where LazyRecordList reduces count after parsing failure.
    /// </summary>
    private sealed class ThrowingRecordList : IReadOnlyList<Record>
    {
        private readonly Record[] _goodRecords;
        private readonly int _faultAtIndex;

        public ThrowingRecordList(Record[] goodRecords, int faultAtIndex)
        {
            _goodRecords = goodRecords;
            _faultAtIndex = faultAtIndex;
        }

        // Report count as including the faulting index so MoveNext advances to it
        public int Count => _faultAtIndex + 1;

        public Record this[int index]
        {
            get
            {
                if (index >= _faultAtIndex)
                {
                    throw new ArgumentOutOfRangeException(nameof(index), $"Simulated truncated record at index {index}");
                }

                return _goodRecords[index];
            }
        }

        public IEnumerator<Record> GetEnumerator()
        {
            for (int i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    /// <summary>
    /// An IReadOnlyList&lt;Record&gt; that throws MalformedProtocolDataException on first access.
    /// Simulates a malformed varint in a record batch that causes
    /// "Malformed variable-length integer" during parsing.
    /// </summary>
    private sealed class MalformedProtocolDataThrowingRecordList : IReadOnlyList<Record>
    {
        public int Count => 1;

        public Record this[int index]
        {
            get
            {
                throw new MalformedProtocolDataException("Malformed variable-length integer");
            }
        }

        public IEnumerator<Record> GetEnumerator()
        {
            yield return this[0];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    /// <summary>
    /// An IReadOnlyList&lt;Record&gt; that throws OperationCanceledException on first access.
    /// Used to verify that OperationCanceledException propagates through the catch block.
    /// </summary>
    private sealed class CancellationThrowingRecordList : IReadOnlyList<Record>
    {
        public int Count => 1;

        public Record this[int index]
        {
            get
            {
                throw new OperationCanceledException("Simulated cancellation during record access");
            }
        }

        public IEnumerator<Record> GetEnumerator()
        {
            yield return this[0];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    /// <summary>
    /// A simple capturing logger factory and logger for verifying log output.
    /// </summary>
    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        private CapturingLogger? _logger;

        public ILogger CreateLogger(string categoryName)
        {
            _logger ??= new CapturingLogger();
            return _logger;
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }
        public void Dispose()
        {
        }

        public CapturingLogger GetLogger()
        {
            return _logger ?? throw new InvalidOperationException("No logger was created — CreateLogger was never called");
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<LogEntry> Entries
        {
            get;
        } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }
        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }

    private sealed record LogEntry(LogLevel LogLevel, string Message, Exception? Exception);

    #endregion
}
