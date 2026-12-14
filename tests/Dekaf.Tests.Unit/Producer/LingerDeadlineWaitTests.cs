using System.Diagnostics;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for the linger loop's deadline-based wait (issue #2114): instead of polling a
/// fixed 1 ms timer, the loop sleeps until the earliest pending batch can reach its
/// linger deadline and is re-armed by wakeup signals when that deadline shortens.
/// </summary>
public class LingerDeadlineWaitTests
{
    private static ProducerOptions CreateOptions(int lingerMs)
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            LingerMs = lingerMs
        };
    }

    private static ValueTask<bool> AppendAsync(
        RecordAccumulator accumulator,
        PooledValueTaskSource<RecordMetadata>? completionSource = null,
        int partition = 0)
    {
        return accumulator.AppendAsync(
            "test-topic",
            partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completionSource,
            callback: null,
            CancellationToken.None);
    }

    private static long GetOldestBatchHint(RecordAccumulator accumulator)
    {
        return AccumulatorTestHelpers.GetPrivateField<long>(accumulator, "_oldestBatchCreatedTicks");
    }

    private static int GetUnsealedBatchCount(RecordAccumulator accumulator)
    {
        return AccumulatorTestHelpers.GetPrivateField<int>(accumulator, "_unsealedBatchCount");
    }

    private static void ExpireCurrentBatch(RecordAccumulator accumulator, int partition)
    {
        if (!accumulator.TryGetBatch("test-topic", partition, out PartitionBatch? batch))
        {
            throw new InvalidOperationException("Expected an open batch.");
        }

        long expiredTicks = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 120;
        AccumulatorTestHelpers.SetPrivateField(batch!, "_createdStopwatchTimestamp", expiredTicks);
        AccumulatorTestHelpers.SetPrivateField(accumulator, "_oldestBatchCreatedTicks", expiredTicks);
    }

    [Test]
    [Arguments(6, true, true)]
    [Arguments(8, true, true)]
    [Arguments(9, true, false)]
    [Arguments(6, false, false)]
    public async Task TransactionalLinger_CoalescesSenderWakeOnlyForSmallSweeps(
        int partitions, bool transactional, bool coalesce)
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000)) { IsTransactional = transactional };
        for (int partition = 0; partition < partitions; partition++)
        {
            await AppendAsync(accumulator, partition: partition);
            ExpireCurrentBatch(accumulator, partition);
        }

        int published = 0;
        bool earlyWake = false;
        accumulator.BeforeCompletedBatchPublishForTest = () =>
        {
            if (++published == 2)
            {
                earlyWake = accumulator.WaitForWakeupAsync(0).GetAwaiter().GetResult();
            }
        };

        await accumulator.ExpireLingerAsync(CancellationToken.None);
        await Assert.That(published).IsEqualTo(partitions);
        await Assert.That(earlyWake).IsEqualTo(!coalesce);
        await Assert.That(await accumulator.WaitForWakeupAsync(0)).IsTrue();
        for (int partition = 0; partition < partitions; partition++)
        {
            await Assert.That(accumulator.TryDrainPublishedBatch(out ReadyBatch? batch)).IsTrue();
            LeakGateHarness.RetireBatch(accumulator, batch!, offset: 0);
        }
    }

    [Test]
    public async Task TransactionalLinger_SecondPublishFails_WakesSenderForFirstBatch()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000)) { IsTransactional = true };
        for (int partition = 0; partition < 2; partition++)
        {
            await AppendAsync(accumulator, partition: partition);
            ExpireCurrentBatch(accumulator, partition);
        }

        int attempts = 0;
        accumulator.BeforeCompletedBatchPublishForTest = () =>
        {
            if (++attempts == 2)
            {
                throw new InvalidOperationException("Second publication failed.");
            }
        };

        await Assert.That(async () => await accumulator.ExpireLingerAsync(CancellationToken.None))
            .Throws<InvalidOperationException>()
            .WithMessage("Second publication failed.");

        await Assert.That(await accumulator.WaitForWakeupAsync(0)).IsTrue();
        await Assert.That(accumulator.TryDrainPublishedBatch(out ReadyBatch? batch)).IsTrue();
        LeakGateHarness.RetireBatch(accumulator, batch!, offset: 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReactivatedDeferredBatch_WithYoungerBatch_SealsOnNextSweep(bool unmute)
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        var topicPartition = new TopicPartition("test-topic", 0);
        ReadyBatch? predecessor = null;
        if (unmute)
        {
            accumulator.MutePartition(topicPartition);
        }
        else
        {
            await AppendAsync(accumulator);
            await AccumulatorTestHelpers.SealAllAsync(accumulator);
            await Assert.That(accumulator.TryDrainBatch(out predecessor)).IsTrue();
        }

        await AppendAsync(accumulator);
        ExpireCurrentBatch(accumulator, partition: 0);
        await AppendAsync(accumulator, partition: 1);
        await accumulator.ExpireLingerAsync(CancellationToken.None);
        await Assert.That(GetUnsealedBatchCount(accumulator)).IsEqualTo(2);
        await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(120_000)).IsGreaterThan(30_000);
        await Assert.That(await accumulator.WaitForLingerWakeupAsync(5_000)).IsTrue();

        if (unmute)
        {
            accumulator.UnmutePartition(topicPartition);
        }
        else
        {
            LeakGateHarness.RetireBatch(accumulator, predecessor!, offset: 0);
        }

        await Assert.That(await accumulator.WaitForLingerWakeupAsync(5_000)).IsTrue();
        await accumulator.ExpireLingerAsync(CancellationToken.None);

        await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsFalse();
        await Assert.That(accumulator.TryGetBatch("test-topic", 1, out _)).IsTrue();
        await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(120_000)).IsGreaterThan(30_000);
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? reactivated)).IsTrue();
        LeakGateHarness.RetireBatch(accumulator, reactivated!, offset: 1);
    }

    [Test]
    public async Task DeferredBatchReactivatedAfterSweepSnapshot_IsNotSkippedByNextSweep()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        await AppendAsync(accumulator);
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(out ReadyBatch? predecessor)).IsTrue();
        await AppendAsync(accumulator);
        ExpireCurrentBatch(accumulator, partition: 0);
        await AppendAsync(accumulator, partition: 1);
        await accumulator.ExpireLingerAsync(CancellationToken.None);

        // A third expired batch forces a sweep while partition 0 is absent from its snapshot.
        await AppendAsync(accumulator, partition: 2);
        ExpireCurrentBatch(accumulator, partition: 2);
        accumulator.AfterLingerQueueSnapshotForTest = () => LeakGateHarness.RetireBatch(accumulator, predecessor!, offset: 0);
        try
        {
            await accumulator.ExpireLingerAsync(CancellationToken.None);
        }
        finally
        {
            accumulator.AfterLingerQueueSnapshotForTest = null;
        }

        await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsTrue();
        await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(120_000)).IsEqualTo(1);
        await accumulator.ExpireLingerAsync(CancellationToken.None);
        await Assert.That(accumulator.TryGetBatch("test-topic", 0, out _)).IsFalse();
        await Assert.That(accumulator.TryGetBatch("test-topic", 1, out _)).IsTrue();
        while (accumulator.TryDrainBatch(out ReadyBatch? batch))
        {
            LeakGateHarness.RetireBatch(accumulator, batch!, offset: 0);
        }
    }

    [Test]
    public async Task NoBatches_WaitClampedToMaxAndLinger()
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 10_000));
        try
        {
            // No oldest-batch hint: the horizon is the full linger window, capped by maxWaitMs.
            await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(maxWaitMs: 5_000)).IsEqualTo(5_000);
            await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(maxWaitMs: 30_000)).IsEqualTo(10_000);
            // maxWaitMs of 0 (orphan sweep due) still floors at 1 to avoid a busy spin.
            await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(maxWaitMs: 0)).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FireAndForgetBatch_WaitTracksFullLingerDeadline()
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        try
        {
            await AppendAsync(accumulator);

            int waitMs = accumulator.GetMillisUntilEarliestLingerDeadline(maxWaitMs: 120_000);

            // Fresh batch: remaining linger is the full window minus scheduling slop.
            await Assert.That(waitMs).IsGreaterThan(30_000);
            await Assert.That(waitMs).IsLessThanOrEqualTo(60_000);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task AwaitedBatch_WaitShrinksToAwaitedWindow()
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        try
        {
            await AppendAsync(accumulator, pool.Rent());

            int waitMs = accumulator.GetMillisUntilEarliestLingerDeadline(maxWaitMs: 120_000);

            // An awaited produce seals on min(2ms, LingerMs/2), so the wait must not
            // exceed the 2 ms awaited window.
            await Assert.That(waitMs).IsGreaterThanOrEqualTo(1);
            await Assert.That(waitMs).IsLessThanOrEqualTo(2);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task ZeroLinger_WaitFloorsAtOneMillisecond()
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 0));
        try
        {
            await AppendAsync(accumulator);

            // Deadline already passed: floor at 1 ms (the old fixed-tick cadence) instead of 0,
            // which would busy-spin the linger loop.
            await Assert.That(accumulator.GetMillisUntilEarliestLingerDeadline(maxWaitMs: 5_000)).IsEqualTo(1);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FirstAwaitedProduceInExistingBatch_SignalsLingerWakeup()
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        try
        {
            // Fire-and-forget append queues the partition and signals; consume that signal.
            await AppendAsync(accumulator);
            await Assert.That(await accumulator.WaitForLingerWakeupAsync(5_000)).IsTrue();

            Task<bool> wakeup = accumulator.WaitForLingerWakeupAsync(10_000).AsTask();
            await Assert.That(wakeup.IsCompleted).IsFalse();

            // First awaited produce lands in the existing batch: the partition is already
            // linger-queued, so only the awaited 0→1 transition can signal. Without it the
            // linger loop would sleep out the full 60 s deadline it armed for the
            // fire-and-forget batch instead of re-arming on the 2 ms awaited window.
            await AppendAsync(accumulator, pool.Rent());

            await Assert.That(await wakeup.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task NewerFireAndForgetBatch_DoesNotSignalLingerWakeup()
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        try
        {
            await AppendAsync(accumulator, partition: 0);
            await Assert.That(await accumulator.WaitForLingerWakeupAsync(5_000)).IsTrue();

            Task<bool> wakeup = accumulator.WaitForLingerWakeupAsync(100).AsTask();

            // A newer batch cannot shorten the existing batch's linger deadline, so it
            // must not interrupt an active wait that is already armed for that deadline.
            await AppendAsync(accumulator, partition: 1);

            await Assert.That(await wakeup).IsFalse();
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task LingerSweep_RaisesOldestBatchHintToSurvivingBatch(CancellationToken cancellationToken)
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        try
        {
            // Batch A (partition 0): awaited, seals on the 2 ms awaited window.
            await AppendAsync(accumulator, pool.Rent(), partition: 0);
            // Batch B (partition 1): fire-and-forget, survives the sweep for 60 s.
            await AppendAsync(accumulator, partition: 1);

            long hintBeforeSweep = GetOldestBatchHint(accumulator);
            await Assert.That(hintBeforeSweep).IsNotEqualTo(long.MaxValue);

            // Run linger sweeps until batch A expires and seals, leaving only batch B.
            while (GetUnsealedBatchCount(accumulator) != 1)
            {
                await accumulator.ExpireLingerAsync(CancellationToken.None);
                await Task.Delay(5, cancellationToken);
            }

            // The sweep must raise the hint from sealed batch A's creation time to
            // surviving batch B's, so the next deadline wait tracks a live batch instead
            // of flooring at 1 ms against a long-sealed one.
            await Assert.That(GetOldestBatchHint(accumulator)).IsGreaterThan(hintBeforeSweep);
        }
        finally
        {
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task BatchQueuedAfterSweepSnapshot_SignalsLingerWakeup(CancellationToken cancellationToken)
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        using var snapshotTaken = new ManualResetEventSlim();
        using var continueSweep = new ManualResetEventSlim();
        try
        {
            await AppendAsync(accumulator, pool.Rent(), partition: 0);
            await Assert.That(await accumulator.WaitForLingerWakeupAsync(5_000)).IsTrue();

            accumulator.AfterLingerQueueSnapshotForTest = () =>
            {
                snapshotTaken.Set();
                continueSweep.Wait(cancellationToken);
            };

            await Task.Delay(5, cancellationToken);
            var sweep = Task.Run(
                async () => await accumulator.ExpireLingerAsync(CancellationToken.None),
                cancellationToken);

            snapshotTaken.Wait(cancellationToken);
            await AppendAsync(accumulator, partition: 1);
            continueSweep.Set();
            await sweep;

            await Assert.That(await accumulator.WaitForLingerWakeupAsync(100)).IsTrue();
        }
        finally
        {
            continueSweep.Set();
            accumulator.AfterLingerQueueSnapshotForTest = null;
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task BatchQueuedAfterFlushVisitedPartition_SignalsLingerWakeup(CancellationToken cancellationToken)
    {
        var accumulator = new RecordAccumulator(CreateOptions(lingerMs: 60_000));
        using var partitionVisited = new ManualResetEventSlim();
        using var continueFlush = new ManualResetEventSlim();
        try
        {
            await AppendAsync(accumulator, partition: 0);
            await Assert.That(await accumulator.WaitForLingerWakeupAsync(5_000)).IsTrue();

            accumulator.AfterFlushPartitionVisitedForTest = topicPartition =>
            {
                if (topicPartition.Partition != 0)
                {
                    return;
                }

                partitionVisited.Set();
                continueFlush.Wait(cancellationToken);
            };

            var flushSweep = Task.Run(
                async () => await AccumulatorTestHelpers.SealAllAsync(accumulator),
                cancellationToken);

            partitionVisited.Wait(cancellationToken);
            await AppendAsync(accumulator, partition: 0);
            continueFlush.Set();
            await flushSweep;

            await Assert.That(GetUnsealedBatchCount(accumulator)).IsEqualTo(1);
            await Assert.That(await accumulator.WaitForLingerWakeupAsync(100)).IsTrue();
        }
        finally
        {
            continueFlush.Set();
            accumulator.AfterFlushPartitionVisitedForTest = null;
            await accumulator.DisposeAsync();
        }
    }
}
