using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Covers the single-lock span append fast path (admission-lease decision, BufferMemory
/// reservation, encode and commit under one partition-lock hold) with the per-broker admission
/// window enabled — the default configuration. The older admission tests drive the pooled-memory
/// entry points, which never take this path.
/// </summary>
public sealed class SingleLockAdmissionAppendTests
{
    private const string Topic = "single-lock-topic";
    private const int LeaderNodeId = 7;

    private static ProducerOptions CreateOptions(
        long capOverride,
        int batchSize,
        ulong bufferMemory = 64L * 1024 * 1024,
        int lingerMs = 60_000,
        int maxBufferedRecords = 0)
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "single-lock-admission",
            BufferMemory = bufferMemory,
            BatchSize = batchSize,
            LingerMs = lingerMs,
            MaxBlockMs = 30_000,
            DeliveryLatencyTargetMs = 10,
            UnackedByteBudgetCapOverride = capOverride,
            MaxBufferedRecords = maxBufferedRecords,
        };
    }

    private static RecordAccumulator CreateAccumulator(ProducerOptions options)
    {
        return new(options, resolveLeaderId: static (_, _) => LeaderNodeId);
    }

    private static ValueTask<bool> AppendSpansAsync(
        RecordAccumulator accumulator,
        ReadOnlySpan<byte> value,
        int partition = 0,
        CancellationToken cancellationToken = default)
    {
        return accumulator.AppendFromSpansAsync(
            Topic,
            partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            keyData: default,
            keyIsNull: true,
            valueData: value,
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            callback: null,
            cancellationToken);
    }

    private static async ValueTask SealAllAsync(RecordAccumulator accumulator)
    {
        MethodInfo method = typeof(RecordAccumulator).GetMethod(
            "SealBatchesAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (ValueTask)method.Invoke(accumulator, [true, CancellationToken.None])!;
    }

    private static List<ReadyBatch> DrainAll(RecordAccumulator accumulator)
    {
        var batches = new List<ReadyBatch>();
        while (accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
        {
            batches.Add(batch);
        }

        return batches;
    }

    private static int CountRecords(IEnumerable<ReadyBatch> batches)
    {
        return batches.Sum(static batch => batch.RecordBatch.Records.Count);
    }

    private static void RetireAll(RecordAccumulator accumulator, IEnumerable<ReadyBatch> batches)
    {
        int offset = 0;
        foreach (ReadyBatch batch in batches)
        {
            LeakGateHarness.RetireBatch(accumulator, batch, offset++);
        }
    }

    [Test]
    public async Task FastPath_ConsumesOneBatchLease_AndSealRefundsUnusedCredit()
    {
        // BatchSize below the 64 KB quantum cap: one lease per batch covers every record in it.
        const int BatchSize = 4_096;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 1_000_000, BatchSize));
        byte[] value = new byte[100];

        try
        {
            BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(LeaderNodeId)!;

            // First record creates the batch on the two-phase path and takes the batch lease.
            await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            await Assert.That(budget.UnackedBytes).IsEqualTo(BatchSize);

            // Later records commit on the single-lock path from local credit: no new lease.
            for (int i = 0; i < 10; i++)
            {
                await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            }

            await Assert.That(budget.UnackedBytes).IsEqualTo(BatchSize);

            await SealAllAsync(accumulator);
            List<ReadyBatch> batches = DrainAll(accumulator);
            await Assert.That(batches.Count).IsEqualTo(1);
            await Assert.That(CountRecords(batches)).IsEqualTo(11);

            // Seal charges the bytes actually written and hands the unused credit back.
            await Assert.That(budget.UnackedBytes).IsEqualTo(batches[0].DataSize);
            await Assert.That(budget.UnackedBytes).IsLessThan(BatchSize);

            RetireAll(accumulator, batches);
            await Assert.That(budget.UnackedBytes).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FastPath_LeasesBufferMemoryPerBatch_AndSealRefundsTheUnusedLease()
    {
        const int BatchSize = 16_384;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 1_000_000, BatchSize));
        byte[] value = new byte[100];

        try
        {
            // The first record creates the batch on the reservation path (exact reservation);
            // the second takes one BufferMemory lease chunk for the batch.
            await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            long afterFirst = accumulator.BufferedBytes;
            await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            long afterLease = accumulator.BufferedBytes;
            await Assert.That(afterLease - afterFirst).IsGreaterThan(afterFirst);

            // Later records consume the batch's lease: no accumulator-wide charge per record.
            for (int i = 0; i < 20; i++)
            {
                await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            }

            await Assert.That(accumulator.BufferedBytes).IsEqualTo(afterLease);

            await SealAllAsync(accumulator);
            List<ReadyBatch> batches = DrainAll(accumulator);
            await Assert.That(batches.Count).IsEqualTo(1);
            await Assert.That(CountRecords(batches)).IsEqualTo(22);

            // The seal returns the unused lease with the per-record overestimate, leaving
            // exactly the bytes the sender releases on delivery.
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(batches[0].DataSize);

            RetireAll(accumulator, batches);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FastPath_SmallBufferMemory_ReservesEachRecordExactly_AndBackpressuresWhenFull()
    {
        // BufferMemory / 16 is below one record, so no chunk fits: every record reserves exactly
        // its own size and the whole BufferMemory stays usable before backpressure starts. The
        // batch is larger than BufferMemory, so no rotation refunds an overestimate meanwhile.
        const int BufferMemory = 1_600;
        RecordAccumulator accumulator = CreateAccumulator(
            CreateOptions(capOverride: 1_000_000, batchSize: 4_096, bufferMemory: BufferMemory));
        byte[] value = new byte[100];

        try
        {
            await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            long recordSize = accumulator.BufferedBytes;
            int fits = (int)(BufferMemory / recordSize);

            for (int i = 1; i < fits; i++)
            {
                ValueTask<bool> append = AppendSpansAsync(accumulator, value);
                await Assert.That(append.IsCompleted).IsTrue();
                await Assert.That(await append).IsTrue();
                await Assert.That(accumulator.BufferedBytes).IsEqualTo(recordSize * (i + 1));
            }

            ValueTask<bool> blocked = AppendSpansAsync(accumulator, value);
            await Assert.That(blocked.IsCompleted).IsFalse();

            await SealAllAsync(accumulator);
            RetireAll(accumulator, DrainAll(accumulator));
            await Assert.That(await blocked.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task QueuedAppend_ReclaimsUnusedBatchLeases_WhenOnlyTheLeasesKeepItOut()
    {
        // An open batch's unassigned lease must not make a record that fits BufferMemory wait
        // until that batch seals (linger is 60 s here, longer than the wait below).
        const int BufferMemory = 16_384;
        RecordAccumulator accumulator = CreateAccumulator(
            CreateOptions(capOverride: 1_000_000, batchSize: BufferMemory, bufferMemory: BufferMemory));
        byte[] small = new byte[100];

        try
        {
            await Assert.That(await AppendSpansAsync(accumulator, small)).IsTrue();
            long smallRecordSize = accumulator.BufferedBytes;
            await Assert.That(await AppendSpansAsync(accumulator, small)).IsTrue();
            long withLease = accumulator.BufferedBytes;
            long unusedLease = withLease - (2 * smallRecordSize);
            await Assert.That(unusedLease).IsGreaterThan(64);

            // Fits beside the two records, but not beside their batch's unused lease.
            long overhead = smallRecordSize - small.Length;
            byte[] large = new byte[BufferMemory - withLease + (unusedLease / 2) - overhead];
            ValueTask<bool> append = AppendSpansAsync(accumulator, large, partition: 1);

            await Assert.That(await append.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
            await Assert.That(accumulator.BufferedBytes).IsLessThanOrEqualTo(BufferMemory);

            await SealAllAsync(accumulator);
            List<ReadyBatch> batches = DrainAll(accumulator);
            await Assert.That(CountRecords(batches)).IsEqualTo(3);
            RetireAll(accumulator, batches);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task QueuedAppend_ReclaimsLease_ChargedButNotYetTakenByItsBatch()
    {
        // Another partition's append queues for BufferMemory while a lease chunk is charged but
        // its batch has not taken it yet. The queued append must still reclaim that lease once
        // the batch takes it, not wait for the batch to seal (linger is 60 s).
        const int BufferMemory = 16_384;
        RecordAccumulator accumulator = CreateAccumulator(
            CreateOptions(capOverride: 1_000_000, batchSize: BufferMemory, bufferMemory: BufferMemory));
        byte[] small = new byte[100];
        Task<bool>? queuedAppend = null;

        try
        {
            await Assert.That(await AppendSpansAsync(accumulator, small)).IsTrue();
            long smallRecordSize = accumulator.BufferedBytes;
            long overhead = smallRecordSize - small.Length;

            accumulator.AfterBufferLeaseChunkReservedForTest = () =>
            {
                accumulator.AfterBufferLeaseChunkReservedForTest = null;

                // Fits beside the two records, but not beside their batch's unused lease.
                long withLease = accumulator.BufferedBytes;
                long unusedLease = withLease - (2 * smallRecordSize);
                byte[] large = new byte[BufferMemory - withLease + (unusedLease / 2) - overhead];
                long drainEntries = accumulator.PendingAppendDrainEntryCountForTest;
                queuedAppend = Task.Run(() => AppendSpansAsync(accumulator, large, partition: 1).AsTask());

                SpinWait.SpinUntil(() => accumulator.PendingAppendCountForTest == 1, TimeSpan.FromSeconds(10));

                // Give the queued append time to finish its reclaim attempt while this thread
                // still holds the partition lock. A reclaim that scans waits for the lock and
                // never gets this far, so this wait elapses.
                SpinWait.SpinUntil(
                    () => accumulator.PendingAppendDrainEntryCountForTest != drainEntries,
                    TimeSpan.FromSeconds(1));
            };

            await Assert.That(await AppendSpansAsync(accumulator, small)).IsTrue();
            await Assert.That(queuedAppend is not null).IsTrue();
            await Assert.That(await queuedAppend!.WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
            await Assert.That(accumulator.BufferedBytes).IsLessThanOrEqualTo(BufferMemory);

            await SealAllAsync(accumulator);
            List<ReadyBatch> batches = DrainAll(accumulator);
            await Assert.That(CountRecords(batches)).IsEqualTo(3);
            RetireAll(accumulator, batches);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            accumulator.AfterBufferLeaseChunkReservedForTest = null;
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task QueuedAppend_IsNotHeldBackByLease_GrantedWhileTheDrainOwnsItsSnapshot()
    {
        // The drain moves the queued appends out of the queue while it evaluates them. A lease
        // chunk granted to another partition in that window would make the queued append fail
        // its reservation and go back to the queue, where nothing reclaims the lease before the
        // batch seals (linger is 60 s). No chunk may be granted while the drain owns appends.
        const int BufferMemory = 16_384;
        RecordAccumulator accumulator = CreateAccumulator(
            CreateOptions(capOverride: 1_000_000, batchSize: BufferMemory, bufferMemory: BufferMemory));
        byte[] small = new byte[100];
        bool snapshotHookRan = false;

        try
        {
            await Assert.That(await AppendSpansAsync(accumulator, small)).IsTrue();
            long smallRecordSize = accumulator.BufferedBytes;
            long overhead = smallRecordSize - small.Length;

            // The second record takes a lease chunk, which keeps the large record out below.
            await Assert.That(await AppendSpansAsync(accumulator, small)).IsTrue();
            await Assert.That(accumulator.BufferedBytes).IsGreaterThan(2 * smallRecordSize);

            accumulator.AfterPendingAppendDrainSnapshotForTest = () =>
            {
                accumulator.AfterPendingAppendDrainSnapshotForTest = null;
                snapshotHookRan = true;

                // Partition 2 opens a batch, then its second record would take a lease chunk.
                bool appended = Task.Run(async () =>
                        await AppendSpansAsync(accumulator, small, partition: 2)
                        && await AppendSpansAsync(accumulator, small, partition: 2))
                    .Wait(TimeSpan.FromSeconds(10));
                if (!appended)
                {
                    throw new TimeoutException("Partition 2 appends did not complete.");
                }
            };

            // Fits beside the four small records, but not beside a lease chunk on partition 2.
            byte[] large = new byte[BufferMemory - (4 * smallRecordSize) - 200 - overhead];
            Task<bool> queuedAppend = AppendSpansAsync(accumulator, large, partition: 1).AsTask();

            await Assert.That(snapshotHookRan).IsTrue();
            await Assert.That(await queuedAppend.WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
            await Assert.That(accumulator.BufferedBytes).IsLessThanOrEqualTo(BufferMemory);

            await SealAllAsync(accumulator);
            List<ReadyBatch> batches = DrainAll(accumulator);
            await Assert.That(CountRecords(batches)).IsEqualTo(5);
            RetireAll(accumulator, batches);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            accumulator.AfterPendingAppendDrainSnapshotForTest = null;
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FastPath_WithMaxBufferedRecords_ReservesBufferMemoryPerRecord()
    {
        // MaxBufferedRecords needs a record slot per record, so the batch takes no lease.
        RecordAccumulator accumulator = CreateAccumulator(
            CreateOptions(capOverride: 1_000_000, batchSize: 16_384, maxBufferedRecords: 1_000));
        byte[] value = new byte[100];

        try
        {
            await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            long recordSize = accumulator.BufferedBytes;
            for (int i = 1; i < 5; i++)
            {
                await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
                await Assert.That(accumulator.BufferedBytes).IsEqualTo(recordSize * (i + 1));
            }

            await Assert.That(accumulator.BufferedRecords).IsEqualTo(5);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FastPath_ReplenishesLease_WhenBatchLocalCreditIsExhausted()
    {
        // BatchSize above the 64 KB quantum cap: the batch outgrows its first lease and the
        // single-lock path must reserve the next quantum itself.
        const int BatchSize = 128 * 1024;
        const int Quantum = 64 * 1024;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 100_000_000, BatchSize));
        byte[] value = new byte[1_000];

        try
        {
            BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(LeaderNodeId)!;

            for (int i = 0; i < 100; i++)
            {
                await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            }

            // ~100 KB of records: the first lease (64 KB) ran out and exactly one more was taken.
            await Assert.That(budget.UnackedBytes).IsEqualTo(2L * Quantum);
            await Assert.That(accumulator.TryGetBatch(Topic, 0, out PartitionBatch? batch)).IsTrue();
            await Assert.That(batch!.RecordCount).IsEqualTo(100);

            await SealAllAsync(accumulator);
            List<ReadyBatch> batches = DrainAll(accumulator);
            await Assert.That(CountRecords(batches)).IsEqualTo(100);
            await Assert.That(budget.UnackedBytes).IsEqualTo(batches.Sum(static b => (long)b.DataSize));

            RetireAll(accumulator, batches);
            await Assert.That(budget.UnackedBytes).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task ConcurrentFastPathAppends_SamePartition_CommitEveryRecordAndBalanceAccounting(
        CancellationToken cancellationToken)
    {
        // The broker window opens from one BatchSize and only grows with acknowledgements, so a
        // sender stand-in must retire sealed batches while eight threads contend for one
        // partition's lock; every record must land exactly once and both ledgers must return
        // to zero.
        const int ThreadCount = 8;
        const int AppendsPerThread = 500;
        const int BatchSize = 16 * 1024;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 1_000_000_000, BatchSize));
        byte[] value = Encoding.UTF8.GetBytes(new string('v', 200));

        try
        {
            BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(LeaderNodeId)!;
            long retired = 0L;
            using var drainerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var drainer = Task.Run(() => RetireUntilCancelled(accumulator, drainerCts.Token, ref retired), CancellationToken.None);

            int appended = 0;
            Task[] tasks = Enumerable.Range(0, ThreadCount).Select(_ => Task.Run(async () =>
            {
                for (int i = 0; i < AppendsPerThread; i++)
                {
                    if (await AppendSpansAsync(accumulator, value, partition: 0, cancellationToken))
                    {
                        Interlocked.Increment(ref appended);
                    }
                }
            }, cancellationToken)).ToArray();
            await Task.WhenAll(tasks);

            await Assert.That(appended).IsEqualTo(ThreadCount * AppendsPerThread);

            await SealAllAsync(accumulator);
            await WaitForRetiredAsync(ThreadCount * AppendsPerThread, () => Volatile.Read(ref retired), cancellationToken);
            drainerCts.Cancel();
            await drainer;

            await Assert.That(Volatile.Read(ref retired)).IsEqualTo(ThreadCount * AppendsPerThread);
            await Assert.That(budget.UnackedBytes).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
            await Assert.That(budget.AccountingUnderflowCount).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    /// <summary>Sender stand-in: retires every sealed batch the production way until cancelled.</summary>
    private static void RetireUntilCancelled(RecordAccumulator accumulator, CancellationToken cancellationToken, ref long retired)
    {
        long offset = 0L;
        var spinner = new SpinWait();
        while (!cancellationToken.IsCancellationRequested)
        {
            if (accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
            {
                int recordCount = batch.RecordBatch.Records.Count;
                LeakGateHarness.RetireBatch(accumulator, batch, offset++);
                Interlocked.Add(ref retired, recordCount);
                spinner.Reset();
            }
            else
            {
                spinner.SpinOnce();
            }
        }
    }

    private static async Task WaitForRetiredAsync(long expected, Func<long> retired, CancellationToken cancellationToken)
    {
        while (retired() < expected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(5, cancellationToken);
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task ConcurrentFastPathAppends_TinyBufferMemory_NeverExceedsLimitAndDrainToZero(
        CancellationToken cancellationToken)
    {
        // BufferMemory holds three batches; appends must alternate between the single-lock fast
        // path and BufferMemory backpressure without losing a record or leaking a refund.
        const int ThreadCount = 4;
        const int AppendsPerThread = 400;
        const int BatchSize = 8 * 1024;
        ProducerOptions options = CreateOptions(
            capOverride: 1_000_000_000,
            BatchSize,
            bufferMemory: 3UL * BatchSize,
            lingerMs: 0);
        RecordAccumulator accumulator = CreateAccumulator(options);
        byte[] value = new byte[300];

        try
        {
            BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(LeaderNodeId)!;
            long retired = 0L;
            using var drainerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var drainer = Task.Run(() => RetireUntilCancelled(accumulator, drainerCts.Token, ref retired), CancellationToken.None);

            int appended = 0;
            Task[] tasks = Enumerable.Range(0, ThreadCount).Select(_ => Task.Run(async () =>
            {
                for (int i = 0; i < AppendsPerThread; i++)
                {
                    if (await AppendSpansAsync(accumulator, value, partition: 0, cancellationToken))
                    {
                        Interlocked.Increment(ref appended);
                    }
                }
            }, cancellationToken)).ToArray();
            await Task.WhenAll(tasks);

            await Assert.That(appended).IsEqualTo(ThreadCount * AppendsPerThread);

            // Seal the trailing partial batch and let the drainer retire everything.
            await SealAllAsync(accumulator);
            await WaitForRetiredAsync(ThreadCount * AppendsPerThread, () => Volatile.Read(ref retired), cancellationToken);
            drainerCts.Cancel();
            await drainer;

            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
            await Assert.That(budget.UnackedBytes).IsEqualTo(0);
            await Assert.That(budget.AccountingUnderflowCount).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FastPath_BlockedByBrokerBudget_FallsBackAndRecordsAdmissionBlock()
    {
        // Cap of 1 byte: the first sealed batch puts the broker over budget.
        const int BatchSize = 4_096;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 1, BatchSize));
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        byte[] value = new byte[100];

        try
        {
            BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(LeaderNodeId)!;
            await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            await SealAllAsync(accumulator);
            await Assert.That(budget.IsOverBudget()).IsTrue();

            long blockEventsBefore = budget.AdmissionBlockEvents;
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            bool admitted = accumulator.TryAppendFromSpansWithCompletion(
                Topic, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                keyData: default, keyIsNull: true, value, valueIsNull: false,
                headers: null, headerCount: 0, completion);

            await Assert.That(admitted).IsFalse();
            await Assert.That(budget.AdmissionBlockEvents).IsGreaterThan(blockEventsBefore);

            // Nothing was reserved by the refused attempt.
            List<ReadyBatch> sealedBatches = DrainAll(accumulator);
            await Assert.That(accumulator.BufferedBytes)
                .IsEqualTo(sealedBatches.Sum(static b => (long)b.DataSize));

            RetireAll(accumulator, sealedBatches);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
            await Assert.That(budget.UnackedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task QueuedSpanAppend_LandsInNewBatch_AfterRotationAndChargedBatchExit(
        CancellationToken cancellationToken)
    {
        const int BatchSize = 4_096;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 1, BatchSize));
        byte[] value = new byte[100];

        try
        {
            BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(LeaderNodeId)!;
            await Assert.That(await AppendSpansAsync(accumulator, value, partition: 0, cancellationToken)).IsTrue();
            await SealAllAsync(accumulator);
            List<ReadyBatch> charged = DrainAll(accumulator);
            await Assert.That(charged.Count).IsEqualTo(1);
            await Assert.That(budget.IsOverBudget()).IsTrue();

            // Over budget: the fast path yields and the record queues behind admission.
            ValueTask<bool> blocked = AppendSpansAsync(accumulator, value, partition: 0, cancellationToken);
            await Assert.That(blocked.IsCompleted).IsFalse();

            // A later fast-path record must not leapfrog the queued one.
            ValueTask<bool> later = AppendSpansAsync(accumulator, value, partition: 0, cancellationToken);
            await Assert.That(later.IsCompleted).IsFalse();

            // Rotation while blocked: the current batch (if any) is sealed away, then the charged
            // batch exits the pipeline and reopens the window for the queued records.
            await SealAllAsync(accumulator);
            RetireAll(accumulator, charged);

            await Assert.That(await blocked).IsTrue();
            await Assert.That(await later).IsTrue();

            await SealAllAsync(accumulator);
            List<ReadyBatch> landed = DrainAll(accumulator);
            await Assert.That(CountRecords(landed)).IsEqualTo(2);

            RetireAll(accumulator, landed);
            await Assert.That(budget.UnackedBytes).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FastPath_HeaderBearingRecords_CommitOnSingleLock_WithIdenticalHeaders()
    {
        const int BatchSize = 64 * 1024;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 1_000_000, BatchSize));
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        using Activity activity = new Activity("single-lock-headers").SetIdFormat(ActivityIdFormat.W3C).Start();
        int twoPhaseEncodes = 0;
        accumulator.AfterReservedAppendEncodedForTest = () => twoPhaseEncodes++;
        byte[] value = new byte[100];
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Header[] expected =
        [
            new("app", "first"u8.ToArray()),
            new("null-value", (byte[]?)null),
            new("non-ascii-\u00fc", new byte[] { 1, 2, 3 }),
            Header.CreateDeferredTraceparent("traceparent", activity),
        ];

        try
        {
            // The first record creates the batch on the two-phase path.
            await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            int twoPhaseEncodesBefore = twoPhaseEncodes;

            // Borrowed headers on the fire-and-forget path. The caller reuses its buffer as soon as
            // the call returns, so the record must already carry its own encoding.
            var borrowed = (Header[])expected.Clone();
            await Assert.That(await accumulator.AppendFromSpansAsync(
                Topic, 0, timestamp, keyData: default, keyIsNull: true, value, valueIsNull: false,
                borrowed, callback: null, partitionCount: 0, RecordAccumulator.NoTransactionalGeneration,
                CancellationToken.None)).IsTrue();
            borrowed.AsSpan().Fill(new Header("overwritten", "x"u8.ToArray()));

            // Borrowed headers on the awaited path.
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            borrowed = (Header[])expected.Clone();
            await Assert.That(accumulator.TryAppendFromSpansWithCompletion(
                Topic, 0, timestamp, keyData: default, keyIsNull: true, value, valueIsNull: false,
                borrowed, completion, partitionCount: 0, RecordAccumulator.NoTransactionalGeneration)).IsTrue();
            borrowed.AsSpan().Fill(new Header("overwritten", "x"u8.ToArray()));

            // A pooled array (a record with more headers than the producer's stack buffer).
            Header[] pooled = RecordAccumulator.RentPooledHeaders(expected);
            await Assert.That(await accumulator.AppendFromSpansAsync(
                Topic, 0, timestamp, keyData: default, keyIsNull: true, value, valueIsNull: false,
                pooled, expected.Length, callback: null, CancellationToken.None)).IsTrue();

            await Assert.That(twoPhaseEncodes).IsEqualTo(twoPhaseEncodesBefore);

            await SealAllAsync(accumulator);
            List<ReadyBatch> batches = DrainAll(accumulator);
            await Assert.That(batches.Count).IsEqualTo(1);
            List<Header[]> encoded = ReadRecordHeaders(batches[0]);
            await Assert.That(encoded.Count).IsEqualTo(4);
            for (int record = 1; record < encoded.Count; record++)
            {
                await AssertHeadersEncodedAsync(encoded[record], expected, activity);
            }

            RetireAll(accumulator, batches);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
            RecordMetadata metadata = await completion.Task;
            await Assert.That(metadata.Topic).IsEqualTo(Topic);
        }
        finally
        {
            accumulator.AfterReservedAppendEncodedForTest = null;
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task BorrowedHeaders_RecordMissesFastPath_QueuedRecordOwnsItsHeaderCopy(
        CancellationToken cancellationToken)
    {
        const int BatchSize = 4_096;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 1, BatchSize));
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        byte[] value = new byte[100];
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Header[] expected =
        [
            new("app", "first"u8.ToArray()),
            new("null-value", (byte[]?)null),
            new("non-ascii-\u00fc", new byte[] { 1, 2, 3 }),
        ];
        var overwrite = new Header("overwritten", "x"u8.ToArray());

        try
        {
            BrokerUnackedByteBudget budget = accumulator.GetBrokerUnackedBudget(LeaderNodeId)!;
            await Assert.That(await AppendSpansAsync(accumulator, value, partition: 0, cancellationToken)).IsTrue();
            await SealAllAsync(accumulator);
            List<ReadyBatch> charged = DrainAll(accumulator);
            await Assert.That(budget.IsOverBudget()).IsTrue();

            // Over budget: the awaited entry declines the record, and the caller keeps its headers
            // untouched to hand to the queued path.
            var awaitedBorrowed = (Header[])expected.Clone();
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            await Assert.That(accumulator.TryAppendFromSpansWithCompletion(
                Topic, 0, timestamp, keyData: default, keyIsNull: true, value, valueIsNull: false,
                awaitedBorrowed, completion, partitionCount: 0,
                RecordAccumulator.NoTransactionalGeneration)).IsFalse();
            for (int i = 0; i < expected.Length; i++)
            {
                await Assert.That(awaitedBorrowed[i].Key).IsEqualTo(expected[i].Key);
            }

            // The fire-and-forget entry queues the record. The caller reuses its buffer before the
            // record lands, so the queued record must own a copy of the headers.
            var borrowed = (Header[])expected.Clone();
            ValueTask<bool> blocked = accumulator.AppendFromSpansAsync(
                Topic, 0, timestamp, keyData: default, keyIsNull: true, value, valueIsNull: false,
                borrowed, callback: null, partitionCount: 0, RecordAccumulator.NoTransactionalGeneration,
                cancellationToken);
            await Assert.That(blocked.IsCompleted).IsFalse();
            borrowed.AsSpan().Fill(overwrite);

            await SealAllAsync(accumulator);
            RetireAll(accumulator, charged);
            await Assert.That(await blocked).IsTrue();

            await SealAllAsync(accumulator);
            List<ReadyBatch> landed = DrainAll(accumulator);
            await Assert.That(CountRecords(landed)).IsEqualTo(1);
            List<Header[]> encoded = ReadRecordHeaders(landed[0]);
            await AssertHeadersEncodedAsync(encoded[0], expected, activity: null);

            RetireAll(accumulator, landed);
            await Assert.That(budget.UnackedBytes).IsEqualTo(0);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task MemoryManagerHeaderValue_TakesReservationPath_AndEncodesOutsideLock()
    {
        const int BatchSize = 64 * 1024;
        RecordAccumulator accumulator = CreateAccumulator(CreateOptions(capOverride: 1_000_000, BatchSize));
        int twoPhaseEncodes = 0;
        accumulator.AfterReservedAppendEncodedForTest = () => twoPhaseEncodes++;
        byte[] value = new byte[100];
        using var manager = new ArrayMemoryManager([7, 8, 9]);
        Header[] headers = [new("managed", manager.Memory)];

        try
        {
            await Assert.That(await AppendSpansAsync(accumulator, value)).IsTrue();
            int twoPhaseEncodesBefore = twoPhaseEncodes;

            await Assert.That(await accumulator.AppendFromSpansAsync(
                Topic, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), keyData: default, keyIsNull: true,
                value, valueIsNull: false, headers, callback: null, partitionCount: 0,
                RecordAccumulator.NoTransactionalGeneration, CancellationToken.None)).IsTrue();

            // GetSpan is caller code; the reservation path runs it outside the partition lock.
            await Assert.That(twoPhaseEncodes).IsEqualTo(twoPhaseEncodesBefore + 1);
            await Assert.That(manager.GetSpanCalls).IsGreaterThan(0);

            await SealAllAsync(accumulator);
            List<ReadyBatch> batches = DrainAll(accumulator);
            List<Header[]> encoded = ReadRecordHeaders(batches[0]);
            await Assert.That(encoded[1][0].Key).IsEqualTo("managed");
            await Assert.That(encoded[1][0].Value.ToArray()).IsEquivalentTo(new byte[] { 7, 8, 9 });

            RetireAll(accumulator, batches);
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            accumulator.AfterReservedAppendEncodedForTest = null;
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task EstimateRecordSize_ReturnsHeaderSizeThatComputeBodySizeAccepts()
    {
        using var manager = new ArrayMemoryManager([1, 2]);
        Header[] headers =
        [
            new("a", "value"u8.ToArray()),
            new("null", (byte[]?)null),
            new("\u00fc", new byte[300]),
        ];

        int estimate = PartitionBatch.EstimateRecordSize(
            3, 10, headers, out int headersEncodedSize, out bool encodeUnderLock);

        await Assert.That(headersEncodedSize).IsEqualTo(Record.CalculateHeadersSize(headers));
        await Assert.That(estimate).IsEqualTo(PartitionBatch.EstimateRecordSize(3, 10, headers, headers.Length));
        await Assert.That(encodeUnderLock).IsTrue();
        await Assert.That(Record.ComputeBodySize(5, 2, false, 3, false, 10, headers.Length, headersEncodedSize))
            .IsEqualTo(Record.ComputeBodySize(5, 2, false, 3, false, 10, headers, headers.Length));

        Header[] managed = [headers[0], new("managed", manager.Memory)];
        PartitionBatch.EstimateRecordSize(3, 10, managed, out _, out bool managedEncodeUnderLock);
        await Assert.That(managedEncodeUnderLock).IsFalse();
    }

    private static List<Header[]> ReadRecordHeaders(ReadyBatch batch)
    {
        var writer = new ArrayBufferWriter<byte>();
        batch.RecordBatch.Write(writer);
        var reader = new KafkaProtocolReader(writer.WrittenMemory);
        using var parsed = RecordBatch.Read(ref reader);
        var result = new List<Header[]>(parsed.Records.Count);
        for (int i = 0; i < parsed.Records.Count; i++)
        {
            Record record = parsed.Records[i];
            var headers = new Header[record.EffectiveHeaderCount];
            for (int h = 0; h < headers.Length; h++)
            {
                Header header = record.Headers![h];
                headers[h] = new Header(header.Key, header.IsValueNull ? null : header.Value.ToArray());
            }

            result.Add(headers);
        }

        return result;
    }

    private static async Task AssertHeadersEncodedAsync(Header[] actual, Header[] expected, Activity? activity)
    {
        await Assert.That(actual.Length).IsEqualTo(expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            await Assert.That(actual[i].Key).IsEqualTo(expected[i].Key);
            await Assert.That(actual[i].IsValueNull).IsEqualTo(expected[i].IsValueNull);
            byte[]? expectedValue = expected[i].HasDeferredTraceparent
                ? EncodeTraceparent(activity!)
                : expected[i].IsValueNull ? null : expected[i].Value.ToArray();
            if (expectedValue is not null)
            {
                await Assert.That(actual[i].Value.ToArray()).IsEquivalentTo(expectedValue);
            }
        }
    }

    private static byte[] EncodeTraceparent(Activity activity)
    {
        byte[] traceparent = new byte[Header.TraceparentLength];
        Dekaf.Diagnostics.TraceContextPropagator.WriteTraceparentUnchecked(activity, traceparent);
        return traceparent;
    }

    private sealed class ArrayMemoryManager(byte[] buffer) : MemoryManager<byte>
    {
        public int GetSpanCalls
        {
            get; private set;
        }

        public override Span<byte> GetSpan()
        {
            GetSpanCalls++;
            return buffer;
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            throw new NotSupportedException();
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
