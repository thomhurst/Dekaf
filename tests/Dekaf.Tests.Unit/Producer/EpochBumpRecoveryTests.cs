using System.Buffers;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Unit tests for epoch bump recovery (KIP-360) for idempotent producers.
/// Tests the building blocks: RecordBatch.WithProducerState, ReadyBatch.RewriteRecordBatch,
/// sequence number reset, PartitionInflightTracker.IsHeadOfLine, ErrorCode classification,
/// and the TimestampDelta VarLong fix.
/// </summary>
public sealed class EpochBumpRecoveryTests
{
    private static readonly TopicPartition s_tp0 = new("test-topic", 0);
    private static readonly TopicPartition s_tp1 = new("test-topic", 1);
    private static readonly TopicPartition s_tp2 = new("other-topic", 0);

    #region RecordBatch.WithProducerState Tests

    [Test]
    public async Task WithProducerState_CopiesAllFieldsAndUpdatesProducerState()
    {
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                Key = new byte[] { 1, 2, 3 },
                Value = new byte[] { 4, 5, 6 },
            },
            new()
            {
                TimestampDelta = 100,
                OffsetDelta = 1,
                Key = new byte[] { 7, 8 },
                Value = new byte[] { 9, 10 },
            }
        };

        var original = new RecordBatch
        {
            BaseOffset = 42,
            BatchLength = 100,
            PartitionLeaderEpoch = 5,
            Magic = 2,
            Crc = 12345,
            Attributes = RecordBatchAttributes.None,
            LastOffsetDelta = 1,
            BaseTimestamp = 1000000L,
            MaxTimestamp = 1000100L,
            ProducerId = 100,
            ProducerEpoch = 3,
            BaseSequence = 50,
            Records = records
        };

        RecordBatch newBatch = original.WithProducerState(producerId: 200, producerEpoch: 4, baseSequence: 0);

        // Updated fields
        await Assert.That(newBatch.ProducerId).IsEqualTo(200);
        await Assert.That(newBatch.ProducerEpoch).IsEqualTo((short)4);
        await Assert.That(newBatch.BaseSequence).IsEqualTo(0);

        // Copied fields (unchanged)
        await Assert.That(newBatch.BaseOffset).IsEqualTo(42);
        await Assert.That(newBatch.PartitionLeaderEpoch).IsEqualTo(5);
        await Assert.That(newBatch.Magic).IsEqualTo((byte)2);
        await Assert.That(newBatch.Attributes).IsEqualTo(RecordBatchAttributes.None);
        await Assert.That(newBatch.LastOffsetDelta).IsEqualTo(1);
        await Assert.That(newBatch.BaseTimestamp).IsEqualTo(1000000L);
        await Assert.That(newBatch.MaxTimestamp).IsEqualTo(1000100L);

        // CRC zeroed (recomputed during Write)
        await Assert.That(newBatch.Crc).IsEqualTo(0u);

        // Records reference shared (same instance)
        await Assert.That(newBatch.Records).IsSameReferenceAs(original.Records);
    }

    [Test]
    public async Task WithProducerState_ProducesValidCrcOnWrite()
    {
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                IsKeyNull = true,
                Value = new byte[] { 1, 2, 3 },
            }
        };

        var original = new RecordBatch
        {
            BaseOffset = 0,
            PartitionLeaderEpoch = -1,
            Magic = 2,
            Attributes = RecordBatchAttributes.None,
            LastOffsetDelta = 0,
            BaseTimestamp = 1000L,
            MaxTimestamp = 1000L,
            ProducerId = 100,
            ProducerEpoch = 1,
            BaseSequence = 10,
            Records = records
        };

        RecordBatch rewritten = original.WithProducerState(producerId: 100, producerEpoch: 2, baseSequence: 0);

        // Write and read back — CRC computed during Write, validated during Read
        var buffer = new ArrayBufferWriter<byte>();
        rewritten.Write(buffer);

        await Assert.That(buffer.WrittenCount).IsGreaterThan(0);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.ProducerId).IsEqualTo(100);
        await Assert.That(readBack.ProducerEpoch).IsEqualTo((short)2);
        await Assert.That(readBack.BaseSequence).IsEqualTo(0);
    }

    [Test]
    public async Task WithProducerState_EmptyRecords_WritesAndReadsBack()
    {
        var original = new RecordBatch
        {
            BaseOffset = 0,
            PartitionLeaderEpoch = -1,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            ProducerId = 50,
            ProducerEpoch = 1,
            BaseSequence = 5,
            Records = new List<Record>()
        };

        RecordBatch rewritten = original.WithProducerState(producerId: 50, producerEpoch: 2, baseSequence: 0);

        var buffer = new ArrayBufferWriter<byte>();
        rewritten.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.Records.Count).IsEqualTo(0);
        await Assert.That(readBack.ProducerEpoch).IsEqualTo((short)2);
        await Assert.That(readBack.BaseSequence).IsEqualTo(0);
    }

    [Test]
    public async Task WithProducerState_PreservesTransactionalAttributes()
    {
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                IsKeyNull = true,
                Value = "test"u8.ToArray(),
            }
        };

        var original = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            Attributes = RecordBatchAttributes.IsTransactional,
            ProducerId = 100,
            ProducerEpoch = 1,
            BaseSequence = 0,
            Records = records
        };

        RecordBatch rewritten = original.WithProducerState(producerId: 100, producerEpoch: 2, baseSequence: 0);

        await Assert.That(rewritten.Attributes).IsEqualTo(RecordBatchAttributes.IsTransactional);

        // Verify round-trip preserves the attribute
        var buffer = new ArrayBufferWriter<byte>();
        rewritten.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        bool isTransactional = (readBack.Attributes & RecordBatchAttributes.IsTransactional) != 0;
        await Assert.That(isTransactional).IsTrue();
    }

    [Test]
    public async Task WithProducerState_MultipleRewrites_ProducesValidBatch()
    {
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                Key = "key"u8.ToArray(),
                Value = "value"u8.ToArray(),
            }
        };

        var original = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 5000,
            MaxTimestamp = 5000,
            ProducerId = 100,
            ProducerEpoch = 1,
            BaseSequence = 0,
            Records = records
        };

        // Rewrite multiple times (simulating multiple epoch bumps)
        RecordBatch rewrite1 = original.WithProducerState(producerId: 100, producerEpoch: 2, baseSequence: 0);
        RecordBatch rewrite2 = rewrite1.WithProducerState(producerId: 100, producerEpoch: 3, baseSequence: 0);
        RecordBatch rewrite3 = rewrite2.WithProducerState(producerId: 200, producerEpoch: 0, baseSequence: 5);

        // All should share the same Records reference
        await Assert.That(rewrite3.Records).IsSameReferenceAs(original.Records);

        // Final rewrite should be valid on write/read
        var buffer = new ArrayBufferWriter<byte>();
        rewrite3.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.ProducerId).IsEqualTo(200);
        await Assert.That(readBack.ProducerEpoch).IsEqualTo((short)0);
        await Assert.That(readBack.BaseSequence).IsEqualTo(5);
        await Assert.That(readBack.BaseTimestamp).IsEqualTo(5000L);
        await Assert.That(readBack.Records[0].Key.ToArray()).IsEquivalentTo("key"u8.ToArray());
        await Assert.That(readBack.Records[0].Value.ToArray()).IsEquivalentTo("value"u8.ToArray());
    }

    [Test]
    public async Task WithProducerState_MultipleRecords_AllPreservedOnRoundTrip()
    {
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                Key = "k0"u8.ToArray(),
                Value = "v0"u8.ToArray(),
            },
            new()
            {
                TimestampDelta = 10,
                OffsetDelta = 1,
                Key = "k1"u8.ToArray(),
                Value = "v1"u8.ToArray(),
            },
            new()
            {
                TimestampDelta = 20,
                OffsetDelta = 2,
                IsKeyNull = true,
                Value = "v2"u8.ToArray(),
            }
        };

        var original = new RecordBatch
        {
            BaseOffset = 100,
            BaseTimestamp = 9000,
            MaxTimestamp = 9020,
            LastOffsetDelta = 2,
            ProducerId = 42,
            ProducerEpoch = 5,
            BaseSequence = 100,
            Records = records
        };

        RecordBatch rewritten = original.WithProducerState(producerId: 42, producerEpoch: 6, baseSequence: 0);

        var buffer = new ArrayBufferWriter<byte>();
        rewritten.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.Records.Count).IsEqualTo(3);
        await Assert.That(readBack.Records[0].Key.ToArray()).IsEquivalentTo("k0"u8.ToArray());
        await Assert.That(readBack.Records[0].Value.ToArray()).IsEquivalentTo("v0"u8.ToArray());
        await Assert.That(readBack.Records[1].Key.ToArray()).IsEquivalentTo("k1"u8.ToArray());
        await Assert.That(readBack.Records[1].Value.ToArray()).IsEquivalentTo("v1"u8.ToArray());
        await Assert.That(readBack.Records[2].IsKeyNull).IsTrue();
        await Assert.That(readBack.Records[2].Value.ToArray()).IsEquivalentTo("v2"u8.ToArray());
    }

    [Test]
    public async Task WithProducerState_RecordWithHeaders_PreservedOnRoundTrip()
    {
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                IsKeyNull = true,
                Value = "val"u8.ToArray(),
                Headers = new Header[]
                {
                    new("trace-id", "abc123"u8.ToArray()),
                    new("version", "1"u8.ToArray()),
                },
                HeaderCount = 2
            }
        };

        var original = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            ProducerId = 10,
            ProducerEpoch = 1,
            BaseSequence = 0,
            Records = records
        };

        RecordBatch rewritten = original.WithProducerState(producerId: 10, producerEpoch: 2, baseSequence: 0);

        var buffer = new ArrayBufferWriter<byte>();
        rewritten.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        Record record = readBack.Records[0];
        await Assert.That(record.Headers).IsNotNull();
        await Assert.That(record.HeaderCount).IsEqualTo(2);
        await Assert.That(record.Headers![0].Key).IsEqualTo("trace-id");
        await Assert.That(record.Headers[0].Value.ToArray()).IsEquivalentTo("abc123"u8.ToArray());
        await Assert.That(record.Headers[1].Key).IsEqualTo("version");
    }

    #endregion

    #region ReadyBatch.RewriteRecordBatch Tests

    [Test]
    public async Task RewriteRecordBatch_UpdatesBatchReference()
    {
        var pool = new ReadyBatchPool();
        ReadyBatch batch = pool.Rent();

        var entry = new InflightEntry();
        entry.Initialize(s_tp0, baseSequence: 0, recordCount: 1);
        batch.InflightEntry = entry;

        // Set an initial RecordBatch via reflection (ReadyBatch needs Initialize which is complex)
        System.Reflection.FieldInfo? recordBatchField = typeof(ReadyBatch).GetField("_recordBatch",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            ProducerId = 100,
            ProducerEpoch = 1,
            BaseSequence = 5,
            Records = new List<Record>()
        };

        recordBatchField!.SetValue(batch, originalBatch);
        batch.IsRetry = true;
        await Assert.That(batch.RecordBatch.ProducerEpoch).IsEqualTo((short)1);
        await Assert.That(batch.RecordBatch.BaseSequence).IsEqualTo(5);
        await Assert.That(batch.IsRetry).IsTrue();

        // Rewrite
        RecordBatch newRecordBatch = originalBatch.WithProducerState(producerId: 100, producerEpoch: 2, baseSequence: 0);
        batch.RewriteRecordBatch(newRecordBatch);

        await Assert.That(batch.RecordBatch).IsSameReferenceAs(newRecordBatch);
        await Assert.That(batch.RecordBatch.ProducerEpoch).IsEqualTo((short)2);
        await Assert.That(batch.RecordBatch.BaseSequence).IsEqualTo(0);
        await Assert.That(batch.IsRetry).IsTrue(); // IsRetry preserved across rewrite
    }

    [Test]
    public async Task RewriteRecordBatch_DoesNotAffectOtherProperties()
    {
        var pool = new ReadyBatchPool();
        ReadyBatch batch = pool.Rent();

        System.Reflection.FieldInfo? recordBatchField = typeof(ReadyBatch).GetField("_recordBatch",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        var originalBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            ProducerId = 100,
            ProducerEpoch = 1,
            BaseSequence = 0,
            Records = new List<Record>()
        };

        recordBatchField!.SetValue(batch, originalBatch);

        // Set other properties
        var entry = new InflightEntry();
        entry.Initialize(s_tp0, 0, 1);
        batch.InflightEntry = entry;

        // Rewrite
        RecordBatch newBatch = originalBatch.WithProducerState(producerId: 100, producerEpoch: 2, baseSequence: 0);
        batch.RewriteRecordBatch(newBatch);

        // Other properties should be unaffected
        await Assert.That(batch.InflightEntry).IsSameReferenceAs(entry);
    }

    #endregion

    #region Sequence Number Reset Tests

    [Test]
    public async Task GetAndIncrementSequence_AfterReset_StartsFromZero()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);

        int seq0 = accumulator.GetAndIncrementSequence(s_tp0, 5);
        int seq1 = accumulator.GetAndIncrementSequence(s_tp0, 3);

        await Assert.That(seq0).IsEqualTo(0);
        await Assert.That(seq1).IsEqualTo(5);

        accumulator.ResetSequenceNumbers();

        int seqAfterReset = accumulator.GetAndIncrementSequence(s_tp0, 2);
        await Assert.That(seqAfterReset).IsEqualTo(0);

        int seqNext = accumulator.GetAndIncrementSequence(s_tp0, 4);
        await Assert.That(seqNext).IsEqualTo(2);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task ResetSequenceNumbers_MultiplePartitions_AllReset()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);

        accumulator.GetAndIncrementSequence(s_tp0, 10);
        accumulator.GetAndIncrementSequence(s_tp1, 20);
        accumulator.GetAndIncrementSequence(s_tp2, 30);

        accumulator.ResetSequenceNumbers();

        int seq0 = accumulator.GetAndIncrementSequence(s_tp0, 1);
        int seq1 = accumulator.GetAndIncrementSequence(s_tp1, 1);
        int seq2 = accumulator.GetAndIncrementSequence(s_tp2, 1);

        await Assert.That(seq0).IsEqualTo(0);
        await Assert.That(seq1).IsEqualTo(0);
        await Assert.That(seq2).IsEqualTo(0);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task ResetSequenceNumbers_DoubleReset_NoError()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);

        accumulator.GetAndIncrementSequence(s_tp0, 5);
        accumulator.ResetSequenceNumbers();
        accumulator.ResetSequenceNumbers(); // Double reset should not throw

        int seq = accumulator.GetAndIncrementSequence(s_tp0, 1);
        await Assert.That(seq).IsEqualTo(0);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task ResetSequenceNumbers_EmptyState_NoError()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);

        // Reset with no sequences ever created
        accumulator.ResetSequenceNumbers();

        int seq = accumulator.GetAndIncrementSequence(s_tp0, 1);
        await Assert.That(seq).IsEqualTo(0);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task ResetSequenceNumbers_ConcurrentAccess_ThreadSafe()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);

        // Pre-populate sequences
        for (int i = 0; i < 10; i++)
        {
            accumulator.GetAndIncrementSequence(new TopicPartition("test", i), 100);
        }

        // Reset while concurrent threads are incrementing.
        // Use generous timeouts — CI runners with 16+ parallel tests suffer thread pool
        // starvation that can delay Task.Run/Task.Delay by 10-30x.
        int threadCount = Math.Max(2, Environment.ProcessorCount);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var tasks = new List<Task>();

        for (int i = 0; i < threadCount; i++)
        {
            int partId = i;
            tasks.Add(Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    accumulator.GetAndIncrementSequence(new TopicPartition("test", partId), 1);
                }
            }));
        }

        // Reset a few times during concurrent access
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(200);
            accumulator.ResetSequenceNumbers();
        }

        await cts.CancelAsync();
        await Task.WhenAll(tasks);

        // After reset, sequences should start from 0
        accumulator.ResetSequenceNumbers();
        int seq = accumulator.GetAndIncrementSequence(s_tp0, 1);
        await Assert.That(seq).IsEqualTo(0);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task ResetSequenceNumbers_UpdatesAccumulatorProducerState()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);

        // Set initial producer state
        accumulator.ProducerId = 100;
        accumulator.ProducerEpoch = 1;

        accumulator.GetAndIncrementSequence(s_tp0, 10);

        // Simulate epoch bump: update state and reset sequences
        accumulator.ProducerId = 100;
        accumulator.ProducerEpoch = 2;
        accumulator.ResetSequenceNumbers();

        await Assert.That(accumulator.ProducerId).IsEqualTo(100);
        await Assert.That(accumulator.ProducerEpoch).IsEqualTo((short)2);

        // Sequences start from 0 with new epoch
        int seq = accumulator.GetAndIncrementSequence(s_tp0, 5);
        await Assert.That(seq).IsEqualTo(0);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task RegisterWithNextSequence_OutdatedSnapshot_StampsUnderTheStateThePartitionRestartedUnder()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        using var tracker = new PartitionInflightTracker(enablePruning: false);
        var previous = new ProducerIdAndEpoch(100, 1);
        var current = new ProducerIdAndEpoch(100, 2);
        var untouchedPartition = new TopicPartition("test-topic", 1);
        accumulator.PublishProducerState(previous);
        accumulator.GetAndIncrementSequence(s_tp0, 10, previous, out _);
        accumulator.GetAndIncrementSequence(untouchedPartition, 10, previous, out _);
        accumulator.PublishProducerState(current);

        // Another send loop restarts Tp0 under the current state.
        var restartState = (ProducerIdAndEpoch?)current;
        InflightEntry restartEntry = accumulator.RegisterWithNextSequence(tracker, s_tp0, 3, -1, ref restartState, out bool restarted)!;
        await Assert.That(restartEntry.BaseSequence).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(restartState).IsSameReferenceAs(current);

        // A loop still holding the previous snapshot gets the current state's next sequence, and
        // the state it belongs to, instead of a current-state sequence under the previous epoch.
        var stampState = (ProducerIdAndEpoch?)previous;
        InflightEntry followEntry = accumulator.RegisterWithNextSequence(tracker, s_tp0, 2, -1, ref stampState, out restarted)!;
        await Assert.That(followEntry.BaseSequence).IsEqualTo(3);
        await Assert.That(restarted).IsFalse();
        await Assert.That(stampState).IsSameReferenceAs(current);

        // A partition not restarted yet keeps the snapshot's stamp and counter: an outdated
        // snapshot never restarts it.
        stampState = previous;
        InflightEntry untouchedEntry = accumulator.RegisterWithNextSequence(tracker, untouchedPartition, 2, -1, ref stampState, out restarted)!;
        await Assert.That(untouchedEntry.BaseSequence).IsEqualTo(10);
        await Assert.That(restarted).IsFalse();
        await Assert.That(stampState).IsSameReferenceAs(previous);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task RegisterWithNextSequence_SnapshotTwoStatesBehind_StampsUnderTheIntermediateStateItsCounterRestartedUnder()
    {
        // A send loop keeps state A for its iteration while the producer advances twice: the
        // partition restarts under B, then C is published before anything restarts it again. The
        // counter hands out B's sequences, so the batch must carry B's stamp, not A's (a sequence
        // of one epoch under another) and not C's (C never restarted the partition at 0).
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        using var tracker = new PartitionInflightTracker(enablePruning: false);
        var stateA = new ProducerIdAndEpoch(100, 1);
        var stateB = new ProducerIdAndEpoch(100, 2);
        var stateC = new ProducerIdAndEpoch(100, 3);
        accumulator.PublishProducerState(stateA);
        accumulator.GetAndIncrementSequence(s_tp0, 10, stateA, out _);
        accumulator.PublishProducerState(stateB);
        var restartState = (ProducerIdAndEpoch?)stateB;
        tracker.Complete(accumulator.RegisterWithNextSequence(tracker, s_tp0, 4, -1, ref restartState, out bool restarted)!);
        await Assert.That(restarted).IsTrue();
        accumulator.PublishProducerState(stateC);

        var stampState = (ProducerIdAndEpoch?)stateA;
        InflightEntry entry = accumulator.RegisterWithNextSequence(tracker, s_tp0, 2, -1, ref stampState, out restarted)!;

        await Assert.That(entry.BaseSequence).IsEqualTo(4);
        await Assert.That(restarted).IsFalse();
        await Assert.That(stampState).IsSameReferenceAs(stateB);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task RegisterWithNextSequence_CurrentState_RefusesToClaimAheadOfAnInflightBatchOfThePreviousState()
    {
        // Another send loop claimed and registered a batch under the previous state after this
        // loop last checked the tracker. The restart decision is made under the lock that
        // registration takes, so it sees that batch and refuses: nothing is claimed or registered,
        // so the caller holds its batch. Continuing the previous state's counter instead would
        // send the later sequence on another connection than the unresolved batch, where the
        // broker could receive it first. The partition restarts once the batch is answered.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        using var tracker = new PartitionInflightTracker(enablePruning: false);
        var previous = new ProducerIdAndEpoch(100, 1);
        var current = new ProducerIdAndEpoch(100, 2);
        accumulator.PublishProducerState(previous);
        accumulator.GetAndIncrementSequence(s_tp0, 10, previous, out _);
        var otherLoopState = (ProducerIdAndEpoch?)previous;
        InflightEntry otherLoopEntry = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, -1, ref otherLoopState, out _)!;
        accumulator.PublishProducerState(current);

        var stampState = (ProducerIdAndEpoch?)current;
        InflightEntry? entry = accumulator.RegisterWithNextSequence(tracker, s_tp0, 2, -1, ref stampState, out bool restarted);
        await Assert.That(entry).IsNull();
        await Assert.That(restarted).IsFalse();
        await Assert.That(stampState).IsSameReferenceAs(current);
        await Assert.That(tracker.GetInflightCount(s_tp0)).IsEqualTo(1);
        await Assert.That(accumulator.HasStaleSequenceState(s_tp0, current)).IsTrue();

        // Nothing was claimed: a loop still under the previous state continues right after the
        // other loop's batch.
        var previousState = (ProducerIdAndEpoch?)previous;
        InflightEntry previousEntry = accumulator.RegisterWithNextSequence(tracker, s_tp0, 1, -1, ref previousState, out _)!;
        await Assert.That(previousEntry.BaseSequence).IsEqualTo(15);
        await Assert.That(previousState).IsSameReferenceAs(previous);

        tracker.Complete(otherLoopEntry);
        tracker.Complete(previousEntry);
        stampState = current;
        InflightEntry restartEntry = accumulator.RegisterWithNextSequence(tracker, s_tp0, 3, -1, ref stampState, out restarted)!;
        await Assert.That(restartEntry.BaseSequence).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(stampState).IsSameReferenceAs(current);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task RegisterWithNextSequence_RejectedBatch_RestartsAheadOfItsUnansweredSuccessors()
    {
        // A batch that was sent and definitively rejected (its entry completed) restarts the
        // partition ahead of later batches still in flight, as the send loop's hold allows: they
        // cannot have been appended after it and are re-stamped behind it.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        using var tracker = new PartitionInflightTracker(enablePruning: false);
        var previous = new ProducerIdAndEpoch(100, 1);
        var current = new ProducerIdAndEpoch(100, 2);
        accumulator.PublishProducerState(previous);
        var state = (ProducerIdAndEpoch?)previous;
        InflightEntry rejected = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, -1, ref state, out _)!;
        InflightEntry successor = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, -1, ref state, out _)!;
        accumulator.PublishProducerState(current);
        int rejectedSequence = rejected.BaseSequence;
        tracker.Complete(rejected);

        var stampState = (ProducerIdAndEpoch?)current;
        InflightEntry entry = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, rejectedSequence, ref stampState, out bool restarted)!;
        await Assert.That(successor.BaseSequence).IsEqualTo(5);
        await Assert.That(entry.BaseSequence).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(stampState).IsSameReferenceAs(current);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task RegisterWithNextSequence_AfterRejectedHeadRestart_NothingClaimsAheadOfSuccessorsUntilTheyAreRestamped()
    {
        // The rejected head restarts the partition ahead of its successors S1 and S2, still in
        // flight under the previous state (possibly in another send loop). They are re-stamped
        // behind it, in order; a fresh batch claiming first would land ahead of them.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        using var tracker = new PartitionInflightTracker(enablePruning: false);
        var previous = new ProducerIdAndEpoch(100, 1);
        var current = new ProducerIdAndEpoch(100, 2);
        accumulator.PublishProducerState(previous);
        var state = (ProducerIdAndEpoch?)previous;
        InflightEntry rejected = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, -1, ref state, out _)!;
        InflightEntry successor1 = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, -1, ref state, out _)!;
        InflightEntry successor2 = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, -1, ref state, out _)!;
        accumulator.PublishProducerState(current);
        tracker.Complete(rejected);

        var stampState = (ProducerIdAndEpoch?)current;
        InflightEntry head = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, 0, ref stampState, out bool restarted)!;
        await Assert.That(head.BaseSequence).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();

        // A fresh batch, under the current state or a loop's outdated one, is refused.
        stampState = current;
        await Assert.That(accumulator.RegisterWithNextSequence(tracker, s_tp0, 1, -1, ref stampState, out _)).IsNull();
        stampState = previous;
        await Assert.That(accumulator.RegisterWithNextSequence(tracker, s_tp0, 1, -1, ref stampState, out _)).IsNull();
        await Assert.That(tracker.IsRestartFencedBefore(s_tp0, -1)).IsTrue();
        await Assert.That(tracker.AnyInflightPartition(static (_, _) => false, 0)).IsTrue();

        // S2 rejected first: it waits for S1, which comes before it.
        tracker.Complete(successor2);
        stampState = current;
        await Assert.That(accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, 10, ref stampState, out _)).IsNull();

        // S1, then S2, are re-stamped right behind the head; then the fence is lifted.
        tracker.Complete(successor1);
        stampState = current;
        InflightEntry restamped1 = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, 5, ref stampState, out restarted)!;
        await Assert.That(restamped1.BaseSequence).IsEqualTo(5);
        await Assert.That(restarted).IsFalse();
        InflightEntry restamped2 = accumulator.RegisterWithNextSequence(tracker, s_tp0, 5, 10, ref stampState, out _)!;
        await Assert.That(restamped2.BaseSequence).IsEqualTo(10);
        InflightEntry fresh = accumulator.RegisterWithNextSequence(tracker, s_tp0, 1, -1, ref stampState, out _)!;
        await Assert.That(fresh.BaseSequence).IsEqualTo(15);
        await Assert.That(stampState).IsSameReferenceAs(current);
        await Assert.That(tracker.IsRestartFencedBefore(s_tp0, -1)).IsFalse();
        await Assert.That(tracker.AnyInflightPartition(static (_, _) => false, 0)).IsFalse();

        await accumulator.DisposeAsync();
    }

    #endregion

    #region PartitionInflightTracker.IsHeadOfLine Tests

    [Test]
    public async Task IsHeadOfLine_HeadEntry_ReturnsTrue()
    {
        var tracker = new PartitionInflightTracker();

        InflightEntry entry = tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);

        await Assert.That(tracker.IsHeadOfLine(entry)).IsTrue();

        tracker.Complete(entry);
    }

    [Test]
    public async Task IsHeadOfLine_NonHeadEntry_ReturnsFalse()
    {
        var tracker = new PartitionInflightTracker();

        InflightEntry entry1 = tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);
        InflightEntry entry2 = tracker.Register(s_tp0, baseSequence: 5, recordCount: 3);

        await Assert.That(tracker.IsHeadOfLine(entry1)).IsTrue();
        await Assert.That(tracker.IsHeadOfLine(entry2)).IsFalse();

        // After completing head, successor becomes head
        tracker.Complete(entry1);
        await Assert.That(tracker.IsHeadOfLine(entry2)).IsTrue();

        tracker.Complete(entry2);
    }

    [Test]
    public async Task IsHeadOfLine_UnknownPartition_ReturnsTrueAsDefault()
    {
        var tracker = new PartitionInflightTracker();

        tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);

        // Create an entry for a partition not in tracker
        var otherEntry = new InflightEntry();
        otherEntry.Initialize(s_tp2, 0, 1);

        await Assert.That(tracker.IsHeadOfLine(otherEntry)).IsTrue();
    }

    [Test]
    public async Task IsHeadOfLine_ThreeEntries_MiddleCompletedFirst()
    {
        var tracker = new PartitionInflightTracker();

        InflightEntry entry1 = tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);
        InflightEntry entry2 = tracker.Register(s_tp0, baseSequence: 5, recordCount: 5);
        InflightEntry entry3 = tracker.Register(s_tp0, baseSequence: 10, recordCount: 5);

        await Assert.That(tracker.IsHeadOfLine(entry1)).IsTrue();
        await Assert.That(tracker.IsHeadOfLine(entry2)).IsFalse();
        await Assert.That(tracker.IsHeadOfLine(entry3)).IsFalse();

        // Complete middle entry — head doesn't change
        tracker.Complete(entry2);
        await Assert.That(tracker.IsHeadOfLine(entry1)).IsTrue();
        await Assert.That(tracker.IsHeadOfLine(entry3)).IsFalse();

        // Complete head — entry3 becomes head
        tracker.Complete(entry1);
        await Assert.That(tracker.IsHeadOfLine(entry3)).IsTrue();

        tracker.Complete(entry3);
    }

    [Test]
    public async Task IsHeadOfLine_DifferentPartitions_Independent()
    {
        var tracker = new PartitionInflightTracker();

        InflightEntry entryP0 = tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);
        InflightEntry entryP1 = tracker.Register(s_tp1, baseSequence: 0, recordCount: 5);

        // Both are heads of their respective partitions
        await Assert.That(tracker.IsHeadOfLine(entryP0)).IsTrue();
        await Assert.That(tracker.IsHeadOfLine(entryP1)).IsTrue();

        // Add successor to partition 0 only
        InflightEntry entryP0b = tracker.Register(s_tp0, baseSequence: 5, recordCount: 3);
        await Assert.That(tracker.IsHeadOfLine(entryP0b)).IsFalse();
        await Assert.That(tracker.IsHeadOfLine(entryP1)).IsTrue(); // Unaffected

        tracker.Complete(entryP0);
        tracker.Complete(entryP0b);
        tracker.Complete(entryP1);
    }

    [Test]
    public async Task IsHeadOfLine_AfterCompleteAndReRegister_SimulatesEpochBump()
    {
        // Simulates the epoch bump flow:
        // 1. Register batch with seq=0 → head of line
        // 2. Complete (remove old entry)
        // 3. Re-register with new seq=0 (after epoch bump reset)
        // 4. New entry should be head
        var tracker = new PartitionInflightTracker();

        InflightEntry entry1 = tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);
        await Assert.That(tracker.IsHeadOfLine(entry1)).IsTrue();

        // Simulate epoch bump: complete old entry, re-register with new sequence
        tracker.Complete(entry1);
        await Assert.That(tracker.GetInflightCount(s_tp0)).IsEqualTo(0);

        InflightEntry entry1Rewritten = tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);
        await Assert.That(tracker.IsHeadOfLine(entry1Rewritten)).IsTrue();

        tracker.Complete(entry1Rewritten);
    }

    [Test]
    public async Task IsHeadOfLine_HeadBumped_SuccessorsReRegisterAfter()
    {
        // Simulates multiple batches where head gets epoch bump:
        // entry1 (head) gets OOSN → bumps epoch → complete old + re-register
        // entry2 was non-head → after entry1 completes, entry2 becomes head
        var tracker = new PartitionInflightTracker();

        InflightEntry entry1 = tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);
        InflightEntry entry2 = tracker.Register(s_tp0, baseSequence: 5, recordCount: 3);

        await Assert.That(tracker.IsHeadOfLine(entry1)).IsTrue();
        await Assert.That(tracker.IsHeadOfLine(entry2)).IsFalse();

        // Head (entry1) epoch bumps: complete old entry
        tracker.Complete(entry1);

        // entry2 is now head
        await Assert.That(tracker.IsHeadOfLine(entry2)).IsTrue();

        // entry1 re-registers with new sequence (post-bump)
        InflightEntry entry1New = tracker.Register(s_tp0, baseSequence: 0, recordCount: 5);

        // entry2 is still head (registered before entry1New)
        await Assert.That(tracker.IsHeadOfLine(entry2)).IsTrue();
        await Assert.That(tracker.IsHeadOfLine(entry1New)).IsFalse();

        tracker.Complete(entry2);
        tracker.Complete(entry1New);
    }

    #endregion

    #region ErrorCode Classification Tests

    [Test]
    public async Task OutOfOrderSequenceNumber_IsNotRetriable()
    {
        // OOSN was removed from IsRetriable per KIP-360 — it's handled by epoch bump instead
        await Assert.That(ErrorCode.OutOfOrderSequenceNumber.IsRetriable()).IsFalse();
    }

    [Test]
    public async Task UnknownLeaderEpoch_IsRetriable()
    {
        // UnknownLeaderEpoch was added to IsRetriable per Kafka protocol spec
        await Assert.That(ErrorCode.UnknownLeaderEpoch.IsRetriable()).IsTrue();
    }

    [Test]
    public async Task InvalidProducerEpoch_IsNotRetriable()
    {
        // InvalidProducerEpoch is handled by epoch bump, not generic retry
        await Assert.That(ErrorCode.InvalidProducerEpoch.IsRetriable()).IsFalse();
    }

    [Test]
    public async Task UnknownProducerId_IsNotRetriable()
    {
        // UnknownProducerId is handled by epoch bump, not generic retry
        await Assert.That(ErrorCode.UnknownProducerId.IsRetriable()).IsFalse();
    }

    [Test]
    [MethodDataSource(nameof(EpochBumpErrorCodes))]
    public async Task EpochBumpErrors_HaveCorrectNumericValues(ErrorCode errorCode, short expectedValue)
    {
        short actual = (short)errorCode;
        await Assert.That(actual).IsEqualTo(expectedValue);
    }

    public static IEnumerable<(ErrorCode, short)> EpochBumpErrorCodes()
    {
        yield return (ErrorCode.OutOfOrderSequenceNumber, 45);
        yield return (ErrorCode.InvalidProducerEpoch, 47);
        yield return (ErrorCode.UnknownProducerId, 59);
    }

    [Test]
    public async Task DuplicateSequenceNumber_IsNotRetriable()
    {
        // DuplicateSequenceNumber is treated as success, not retried
        await Assert.That(ErrorCode.DuplicateSequenceNumber.IsRetriable()).IsFalse();
    }

    [Test]
    [MethodDataSource(nameof(NonEpochBumpRetriableErrors))]
    public async Task NonEpochBumpRetriableErrors_DoNotTriggerEpochBump(ErrorCode errorCode)
    {
        // These errors are retriable but should NOT trigger epoch bump
        // They use normal backoff + metadata refresh instead
        await Assert.That(errorCode.IsRetriable()).IsTrue();

        // Verify they're not one of the epoch bump error codes
        bool isEpochBumpError = errorCode is ErrorCode.OutOfOrderSequenceNumber
            or ErrorCode.InvalidProducerEpoch or ErrorCode.UnknownProducerId;
        await Assert.That(isEpochBumpError).IsFalse();
    }

    public static IEnumerable<ErrorCode> NonEpochBumpRetriableErrors()
    {
        yield return ErrorCode.LeaderNotAvailable;
        yield return ErrorCode.NotLeaderOrFollower;
        yield return ErrorCode.RequestTimedOut;
        yield return ErrorCode.NetworkException;
        yield return ErrorCode.NotEnoughReplicas;
        yield return ErrorCode.FencedLeaderEpoch;
        yield return ErrorCode.UnknownLeaderEpoch;
    }

    #endregion

    #region TimestampDelta VarLong Tests

    [Test]
    public async Task Record_TimestampDelta_SupportsLargeValues()
    {
        // TimestampDelta was changed from int to long (VarLong encoding).
        // Values exceeding int.MaxValue should round-trip correctly.
        long largeTimestampDelta = (long)int.MaxValue + 1000L;

        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = largeTimestampDelta,
                OffsetDelta = 0,
                IsKeyNull = true,
                Value = "test"u8.ToArray(),
            }
        };

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000 + largeTimestampDelta,
            ProducerId = -1,
            ProducerEpoch = -1,
            BaseSequence = -1,
            Records = records
        };

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.Records[0].TimestampDelta).IsEqualTo(largeTimestampDelta);
    }

    [Test]
    public async Task Record_TimestampDelta_NegativeValue_RoundTrips()
    {
        // Negative timestamp deltas are valid (e.g. out-of-order messages)
        long negativeTimestampDelta = -500L;

        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = negativeTimestampDelta,
                OffsetDelta = 0,
                IsKeyNull = true,
                Value = "test"u8.ToArray(),
            }
        };

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 10000,
            MaxTimestamp = 10000,
            Records = records
        };

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.Records[0].TimestampDelta).IsEqualTo(negativeTimestampDelta);
    }

    [Test]
    public async Task Record_TimestampDelta_ZeroValue_RoundTrips()
    {
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                IsKeyNull = true,
                Value = "data"u8.ToArray(),
            }
        };

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 5000,
            MaxTimestamp = 5000,
            Records = records
        };

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.Records[0].TimestampDelta).IsEqualTo(0L);
    }

    [Test]
    public async Task Record_TimestampDelta_MaxIntValue_RoundTrips()
    {
        // Edge case: exactly int.MaxValue should work (was the old limit)
        long intMaxDelta = int.MaxValue;

        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = intMaxDelta,
                OffsetDelta = 0,
                IsKeyNull = true,
                Value = "test"u8.ToArray(),
            }
        };

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = intMaxDelta,
            Records = records
        };

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.Records[0].TimestampDelta).IsEqualTo(intMaxDelta);
    }

    [Test]
    public async Task Record_TimestampDelta_VarLongSize_CorrectForLargeValues()
    {
        // VarLong encoding should use more bytes for large values
        int smallDeltaSize = Record.VarLongSize(0);
        int mediumDeltaSize = Record.VarLongSize(1000);
        int largeDeltaSize = Record.VarLongSize((long)int.MaxValue + 1);

        await Assert.That(smallDeltaSize).IsEqualTo(1);
        await Assert.That(mediumDeltaSize).IsGreaterThan(1);
        await Assert.That(largeDeltaSize).IsGreaterThan(mediumDeltaSize);
    }

    [Test]
    public async Task Record_TimestampDelta_MultipleRecords_LargeDeltasBetween()
    {
        // Test multiple records with large inter-record timestamp gaps
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                IsKeyNull = true,
                Value = "first"u8.ToArray(),
            },
            new()
            {
                TimestampDelta = 3_000_000_000L, // ~50 minutes, exceeds int range
                OffsetDelta = 1,
                IsKeyNull = true,
                Value = "second"u8.ToArray(),
            },
            new()
            {
                TimestampDelta = 6_000_000_000L, // ~100 minutes
                OffsetDelta = 2,
                IsKeyNull = true,
                Value = "third"u8.ToArray(),
            }
        };

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000 + 6_000_000_000L,
            LastOffsetDelta = 2,
            Records = records
        };

        var buffer = new ArrayBufferWriter<byte>();
        batch.Write(buffer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);

        await Assert.That(readBack.Records.Count).IsEqualTo(3);
        await Assert.That(readBack.Records[0].TimestampDelta).IsEqualTo(0L);
        await Assert.That(readBack.Records[1].TimestampDelta).IsEqualTo(3_000_000_000L);
        await Assert.That(readBack.Records[2].TimestampDelta).IsEqualTo(6_000_000_000L);
    }

    #endregion

    #region Epoch Bump Flow Simulation Tests

    [Test]
    public async Task EpochBump_SimulatedFlow_SequencesAndTrackerConsistent()
    {
        // Simulates the full epoch bump flow at the building-block level:
        // 1. Accumulator has sequences for a partition
        // 2. Batch is registered in inflight tracker
        // 3. OOSN occurs → complete old entry → reset sequences → get new sequence → re-register
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        var tracker = new PartitionInflightTracker();

        // Step 1: Initial state — produce a batch
        int seq0 = accumulator.GetAndIncrementSequence(s_tp0, 10);
        await Assert.That(seq0).IsEqualTo(0);

        InflightEntry entry0 = tracker.Register(s_tp0, seq0, 10);
        await Assert.That(tracker.IsHeadOfLine(entry0)).IsTrue();

        // Step 2: Another batch follows
        int seq1 = accumulator.GetAndIncrementSequence(s_tp0, 5);
        await Assert.That(seq1).IsEqualTo(10);

        InflightEntry entry1 = tracker.Register(s_tp0, seq1, 5);
        await Assert.That(tracker.IsHeadOfLine(entry1)).IsFalse();

        // Step 3: entry0 gets OOSN (head of line) → epoch bump
        // 3a: Complete old entry
        tracker.Complete(entry0);
        await Assert.That(tracker.IsHeadOfLine(entry1)).IsTrue(); // entry1 promoted

        // 3b: Reset sequences (epoch bump)
        accumulator.ResetSequenceNumbers();

        // 3c: Get new sequence and re-register
        int newSeq0 = accumulator.GetAndIncrementSequence(s_tp0, 10);
        await Assert.That(newSeq0).IsEqualTo(0);

        InflightEntry newEntry0 = tracker.Register(s_tp0, newSeq0, 10);

        // entry1 is still in the tracker (pre-bump), newEntry0 is at the tail
        await Assert.That(tracker.IsHeadOfLine(entry1)).IsTrue();
        await Assert.That(tracker.IsHeadOfLine(newEntry0)).IsFalse();
        await Assert.That(tracker.GetInflightCount(s_tp0)).IsEqualTo(2);

        // Cleanup
        tracker.Complete(entry1);
        tracker.Complete(newEntry0);
        await Assert.That(tracker.GetInflightCount(s_tp0)).IsEqualTo(0);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task EpochBump_MultiplePartitions_OnlyAffectedPartitionResets()
    {
        // When epoch bump resets sequences, ALL partitions reset (matching Java behavior).
        // But inflight entries for unaffected partitions remain valid.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        var tracker = new PartitionInflightTracker();

        // Produce to two partitions
        int seqP0 = accumulator.GetAndIncrementSequence(s_tp0, 10);
        int seqP1 = accumulator.GetAndIncrementSequence(s_tp1, 20);
        InflightEntry entryP0 = tracker.Register(s_tp0, seqP0, 10);
        InflightEntry entryP1 = tracker.Register(s_tp1, seqP1, 20);

        // Epoch bump (resets ALL sequences)
        accumulator.ResetSequenceNumbers();

        // Both partitions start from 0
        int newSeqP0 = accumulator.GetAndIncrementSequence(s_tp0, 5);
        int newSeqP1 = accumulator.GetAndIncrementSequence(s_tp1, 5);
        await Assert.That(newSeqP0).IsEqualTo(0);
        await Assert.That(newSeqP1).IsEqualTo(0);

        // But inflight entries for unaffected partition are still tracked
        await Assert.That(tracker.GetInflightCount(s_tp1)).IsEqualTo(1);
        await Assert.That(tracker.IsHeadOfLine(entryP1)).IsTrue();

        tracker.Complete(entryP0);
        tracker.Complete(entryP1);
        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task EpochBump_RecordBatchRewrite_UpdatesProducerStateAndSequence()
    {
        // End-to-end: create a RecordBatch, simulate epoch bump rewrite, verify round-trip
        var records = new List<Record>
        {
            new()
            {
                TimestampDelta = 0,
                OffsetDelta = 0,
                Key = "key"u8.ToArray(),
                Value = "value"u8.ToArray(),
            }
        };

        // Original batch with old epoch
        var original = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            ProducerId = 42,
            ProducerEpoch = 3,
            BaseSequence = 15,
            Records = records
        };

        // Verify original writes correctly
        var buffer1 = new ArrayBufferWriter<byte>();
        original.Write(buffer1);
        var reader1 = new KafkaProtocolReader(buffer1.WrittenMemory);
        var readBack1 = RecordBatch.Read(ref reader1);
        await Assert.That(readBack1.ProducerEpoch).IsEqualTo((short)3);
        await Assert.That(readBack1.BaseSequence).IsEqualTo(15);

        // Epoch bump: new epoch, sequence reset to 0
        RecordBatch rewritten = original.WithProducerState(producerId: 42, producerEpoch: 4, baseSequence: 0);

        var buffer2 = new ArrayBufferWriter<byte>();
        rewritten.Write(buffer2);
        var reader2 = new KafkaProtocolReader(buffer2.WrittenMemory);
        var readBack2 = RecordBatch.Read(ref reader2);

        await Assert.That(readBack2.ProducerEpoch).IsEqualTo((short)4);
        await Assert.That(readBack2.BaseSequence).IsEqualTo(0);

        // Record data unchanged
        await Assert.That(readBack2.Records[0].Key.ToArray()).IsEquivalentTo("key"u8.ToArray());
        await Assert.That(readBack2.Records[0].Value.ToArray()).IsEquivalentTo("value"u8.ToArray());
    }

    [Test]
    public async Task EpochBump_LazyEpochCheck_StaleBatchRewrite()
    {
        // Simulates the lazy epoch check in SendCoalescedAsync:
        // A batch sealed with epoch=1 is in the channel when epoch bumps to 2.
        // Before sending, the batch should be rewritten with epoch=2 and fresh sequence.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        var tracker = new PartitionInflightTracker();

        // Batch was sealed with old epoch
        int oldSeq = accumulator.GetAndIncrementSequence(s_tp0, 5);
        InflightEntry entry = tracker.Register(s_tp0, oldSeq, 5);

        var records = new List<Record>
        {
            new() { TimestampDelta = 0, OffsetDelta = 0, IsKeyNull = true, Value = "data"u8.ToArray() }
        };

        var staleBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1000,
            MaxTimestamp = 1000,
            ProducerId = 100,
            ProducerEpoch = 1, // Old epoch
            BaseSequence = oldSeq,
            Records = records
        };

        // Epoch bumps
        accumulator.ProducerId = 100;
        accumulator.ProducerEpoch = 2;
        accumulator.ResetSequenceNumbers();
        short currentEpoch = 2;

        // Lazy epoch check detects stale batch
        short batchEpoch = staleBatch.ProducerEpoch;
        await Assert.That(batchEpoch).IsNotEqualTo(currentEpoch);

        // Complete old inflight entry
        tracker.Complete(entry);

        // Get new sequence and rewrite
        int newSeq = accumulator.GetAndIncrementSequence(s_tp0, 5);
        await Assert.That(newSeq).IsEqualTo(0);

        RecordBatch rewritten = staleBatch.WithProducerState(
            accumulator.ProducerId, currentEpoch, newSeq);

        // Re-register with tracker
        InflightEntry newEntry = tracker.Register(s_tp0, newSeq, 5);

        // Verify rewritten batch
        await Assert.That(rewritten.ProducerEpoch).IsEqualTo((short)2);
        await Assert.That(rewritten.BaseSequence).IsEqualTo(0);
        await Assert.That(tracker.IsHeadOfLine(newEntry)).IsTrue();

        // Round-trip validation
        var buffer = new ArrayBufferWriter<byte>();
        rewritten.Write(buffer);
        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var readBack = RecordBatch.Read(ref reader);
        await Assert.That(readBack.ProducerEpoch).IsEqualTo((short)2);
        await Assert.That(readBack.BaseSequence).IsEqualTo(0);

        tracker.Complete(newEntry);
        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task EpochBump_Dedup_AlreadyBumped_SkipsRedundantBump()
    {
        // Simulates the expectedEpoch dedup logic in BumpEpochForRecoveryAsync:
        // When multiple partitions fail with OOSN in the same response,
        // only the first caller bumps, others see epoch already changed.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);

        // Initial state
        accumulator.ProducerEpoch = 1;
        accumulator.GetAndIncrementSequence(s_tp0, 10);
        accumulator.GetAndIncrementSequence(s_tp1, 20);

        // First caller bumps: expectedEpoch=1, currentEpoch=1 → proceed
        short expectedEpoch = 1;
        short currentEpoch = accumulator.ProducerEpoch;
        await Assert.That(currentEpoch).IsEqualTo(expectedEpoch);

        // Simulate successful bump
        accumulator.ProducerEpoch = 2;
        accumulator.ResetSequenceNumbers();

        // Second caller: expectedEpoch=1, currentEpoch=2 → skip (already bumped)
        currentEpoch = accumulator.ProducerEpoch;
        await Assert.That(currentEpoch).IsNotEqualTo(expectedEpoch);

        // Sequences were reset by first caller
        int seq = accumulator.GetAndIncrementSequence(s_tp0, 1);
        await Assert.That(seq).IsEqualTo(0);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task EpochBump_NonEpochBatch_NotRewrittenByLazyCheck()
    {
        // Batches with ProducerEpoch=-1 (pre-initialization) should not be rewritten
        var preInitBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            ProducerId = -1,
            ProducerEpoch = -1,
            BaseSequence = -1,
            Records = new List<Record>()
        };

        short currentEpoch = 5;
        short batchEpoch = preInitBatch.ProducerEpoch;

        // Epoch is -1, which is < 0, so the lazy check condition `batchEpoch >= 0` is false
        bool needsRewrite = batchEpoch >= 0 && batchEpoch != currentEpoch;
        await Assert.That(needsRewrite).IsFalse();
    }

    [Test]
    public async Task EpochBump_MatchingEpoch_NotRewritten()
    {
        // Batch with matching epoch should not be rewritten
        var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 0,
            MaxTimestamp = 0,
            ProducerId = 100,
            ProducerEpoch = 5,
            BaseSequence = 0,
            Records = new List<Record>()
        };

        short currentEpoch = 5;
        short batchEpoch = batch.ProducerEpoch;

        bool needsRewrite = batchEpoch >= 0 && batchEpoch != currentEpoch;
        await Assert.That(needsRewrite).IsFalse();
    }

    #endregion

    #region ReadyBatch Reset and Pool Tests

    [Test]
    public async Task ReadyBatch_Reset_ClearsIsRetryFlag()
    {
        var pool = new ReadyBatchPool();
        ReadyBatch batch = pool.Rent();

        batch.IsRetry = true;
        await Assert.That(batch.IsRetry).IsTrue();

        pool.Return(batch); // Return calls Reset()

        await Assert.That(batch.IsRetry).IsFalse();
    }

    [Test]
    public async Task ReadyBatch_Reset_ClearsInflightEntry()
    {
        var pool = new ReadyBatchPool();
        ReadyBatch batch = pool.Rent();

        var entry = new InflightEntry();
        entry.Initialize(s_tp0, baseSequence: 0, recordCount: 10);
        batch.InflightEntry = entry;

        await Assert.That(batch.InflightEntry).IsNotNull();

        pool.Return(batch); // Return calls Reset()

        await Assert.That(batch.InflightEntry).IsNull();
    }

    #endregion

    #region Per-Partition Sequence Restart (KIP-360 Java-Style, #3342)

    [Test]
    public async Task GetAndIncrementSequence_WithState_RestartsPartitionOncePerPublishedState()
    {
        // The send loop restarts a partition at 0 the first time it stamps a batch under the state
        // the producer published last (Java's maybeUpdateProducerIdAndEpoch); the same state never
        // restarts it twice, and only the published state may restart it at all.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        var epoch1 = new ProducerIdAndEpoch(1234, 1);
        var epoch2 = new ProducerIdAndEpoch(1234, 2);
        accumulator.PublishProducerState(epoch1);
        accumulator.GetAndIncrementSequence(s_tp0, 10);

        // First send under epoch 1 restarts at 0 and continues from there.
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 4, epoch1, out bool restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, epoch1, out restarted)).IsEqualTo(4);
        await Assert.That(restarted).IsFalse();

        // A bump publishes epoch 2: the partition is stale until its next send restarts it once.
        accumulator.PublishProducerState(epoch2);
        await Assert.That(accumulator.HasStaleSequenceState(s_tp0, epoch2)).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 3, epoch2, out restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(accumulator.HasStaleSequenceState(s_tp0, epoch2)).IsFalse();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, epoch2, out restarted)).IsEqualTo(3);
        await Assert.That(restarted).IsFalse();

        // A send loop that still holds epoch 1 must not zero sequences 0..3 in flight under epoch 2.
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, epoch1, out restarted)).IsEqualTo(4);
        await Assert.That(restarted).IsFalse();

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task GetAndIncrementSequence_WithState_LeavesOtherPartitionsAlone()
    {
        // A bump touches no counter. Each partition restarts on its own next send under the new
        // state; the others keep their counters until then.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        var epoch1 = new ProducerIdAndEpoch(1234, 1);
        var epoch2 = new ProducerIdAndEpoch(1234, 2);
        accumulator.PublishProducerState(epoch1);
        accumulator.GetAndIncrementSequence(s_tp0, 10, epoch1, out _);
        accumulator.GetAndIncrementSequence(s_tp1, 20, epoch1, out _);
        accumulator.GetAndIncrementSequence(s_tp2, 30, epoch1, out _);

        accumulator.PublishProducerState(epoch2);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, epoch2, out bool restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();

        await Assert.That(accumulator.HasStaleSequenceState(s_tp0, epoch2)).IsFalse();
        await Assert.That(accumulator.HasStaleSequenceState(s_tp1, epoch2)).IsTrue();
        await Assert.That(accumulator.HasStaleSequenceState(s_tp2, epoch2)).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1)).IsEqualTo(20);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp2, 1)).IsEqualTo(30);

        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1, epoch2, out restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp2, 1, epoch2, out restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task GetAndIncrementSequence_WithoutPublishedState_NeverRestarts()
    {
        // A state the producer has not published, or no state at all (the transactional path),
        // assigns from the counter as it is.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        var unpublished = new ProducerIdAndEpoch(1234, 1);
        accumulator.GetAndIncrementSequence(s_tp0, 10);

        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, unpublished, out bool restarted)).IsEqualTo(10);
        await Assert.That(restarted).IsFalse();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, null, out restarted)).IsEqualTo(11);
        await Assert.That(restarted).IsFalse();

        // A partition that never assigned a sequence has nothing on the wire to wait for.
        await Assert.That(accumulator.HasStaleSequenceState(s_tp1, unpublished)).IsFalse();

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task ResetSequenceNumbers_WithState_PublishesIt_AndPartitionsRestartLazily()
    {
        // A replaced producer ID is the same transition as a bump: every partition restarts at 0
        // on its next send under the new state, not at publication. A partition stamped eagerly
        // would no longer look stale, so the send loop could not hold its first batch under the
        // new ID behind a request still pending under the old one.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        accumulator.GetAndIncrementSequence(s_tp0, 10);
        accumulator.GetAndIncrementSequence(s_tp1, 20);

        var replaced = new ProducerIdAndEpoch(5678, 0);
        accumulator.ResetSequenceNumbers(replaced);

        await Assert.That(accumulator.HasStaleSequenceState(s_tp0, replaced)).IsTrue();
        await Assert.That(accumulator.HasStaleSequenceState(s_tp1, replaced)).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 5, replaced, out bool restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(accumulator.HasStaleSequenceState(s_tp0, replaced)).IsFalse();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 6, replaced, out restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1, replaced, out restarted)).IsEqualTo(5);
        await Assert.That(restarted).IsFalse();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1, replaced, out _)).IsEqualTo(6);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task SequenceArithmetic_WrapsAtTheEndOfTheSequenceSpace()
    {
        // A KIP-126 split numbers its children from the parent's base sequence, and a reenqueued
        // batch is ordered by sequence: both must follow the wrap, not overflow or mis-order.
        await Assert.That(RecordAccumulator.AdvanceSequence(10, 5)).IsEqualTo(15);
        await Assert.That(RecordAccumulator.AdvanceSequence(int.MaxValue, 1)).IsEqualTo(0);
        await Assert.That(RecordAccumulator.AdvanceSequence(int.MaxValue - 1, 4)).IsEqualTo(2);

        await Assert.That(RecordAccumulator.IsSequenceAtOrAfter(7, 7)).IsTrue();
        await Assert.That(RecordAccumulator.IsSequenceAtOrAfter(8, 7)).IsTrue();
        await Assert.That(RecordAccumulator.IsSequenceAtOrAfter(7, 8)).IsFalse();
        await Assert.That(RecordAccumulator.IsSequenceAtOrAfter(2, int.MaxValue - 1)).IsTrue();
        await Assert.That(RecordAccumulator.IsSequenceAtOrAfter(int.MaxValue - 1, 2)).IsFalse();
    }

    [Test]
    public async Task GetAndIncrementSequence_AtTheEndOfTheSequenceSpace_WrapsToZero()
    {
        // Java DefaultRecordBatch.incrementSequence: sequences live in [0, int.MaxValue] and the
        // one after int.MaxValue is 0. A negative base sequence is rejected by the broker and
        // read as "not assigned yet" by the send loop.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);

        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, int.MaxValue - 5)).IsEqualTo(0);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 4)).IsEqualTo(int.MaxValue - 5);
        // Straddles the end: int.MaxValue - 1, int.MaxValue, 0, 1.
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 4)).IsEqualTo(int.MaxValue - 1);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 3)).IsEqualTo(2);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1)).IsEqualTo(5);

        // Ends exactly on int.MaxValue: the next batch starts at 0.
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, int.MaxValue)).IsEqualTo(0);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1)).IsEqualTo(int.MaxValue);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 2)).IsEqualTo(0);
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp1, 1)).IsEqualTo(2);

        await accumulator.DisposeAsync();
    }

    [Test]
    public async Task ResetSequenceNumbers_WithoutState_ClearsStampsWithoutPublishing()
    {
        // The transactional path resets every partition without a producer state. A state the
        // producer publishes afterwards restarts the partition on its next send.
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var accumulator = new RecordAccumulator(options);
        var epoch1 = new ProducerIdAndEpoch(1234, 1);
        accumulator.PublishProducerState(epoch1);
        accumulator.GetAndIncrementSequence(s_tp0, 10, epoch1, out _);

        accumulator.ResetSequenceNumbers();

        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 1)).IsEqualTo(0);
        await Assert.That(accumulator.HasStaleSequenceState(s_tp0, epoch1)).IsTrue();
        await Assert.That(accumulator.GetAndIncrementSequence(s_tp0, 2, epoch1, out bool restarted)).IsEqualTo(0);
        await Assert.That(restarted).IsTrue();

        await accumulator.DisposeAsync();
    }

    #endregion
}
