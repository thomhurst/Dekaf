using System.Buffers;
using System.Reflection;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// <see cref="ProducerOptions.MaxBufferedRecords"/> caps the records the producer buffers, like
/// librdkafka's <c>queue.buffering.max.messages</c> (#4805). A record holds its slot from append
/// until its batch is delivered or fails, and every path that releases a record's BufferMemory
/// reservation must release its slot too, or waiters are stranded.
/// </summary>
/// <remarks>
/// Not parallel with other arena tests: the arena-debt test makes arena rentals fail for real by
/// raising the options' ArenaCapacity beyond the maximum array length.
/// </remarks>
[NotInParallel(nameof(BatchArena))]
public sealed class MaxBufferedRecordsTests
{
    private const string Topic = "max-buffered-records";

    // Distinct from other tests' arena sizes, so pooled arenas of this size belong to this class.
    private const int ArenaCapacityForDebtTest = 37_123;

    private static ProducerOptions CreateOptions(
        int maxBufferedRecords,
        int maxBlockMs = 30_000,
        int batchSize = 16_384,
        int arenaCapacity = 0,
        ulong bufferMemory = 10_000_000)
    {
        return new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "max-buffered-records-test",
            BufferMemory = bufferMemory,
            BatchSize = batchSize,
            ArenaCapacity = arenaCapacity,
            CompressionType = CompressionType.None,
            // Long enough that no batch is sealed by linger during a test.
            LingerMs = 60_000,
            MaxBlockMs = maxBlockMs,
            MaxBufferedRecords = maxBufferedRecords
        };
    }

    [Test]
    public async Task Options_RejectNegativeValue()
    {
        await Assert.That(() => CreateOptions(maxBufferedRecords: -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task Builder_RejectsValueBelowOne(int maxBufferedRecords)
    {
        await Assert.That(() => Kafka.CreateProducer<string, string>().WithMaxBufferedRecords(maxBufferedRecords))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Builder_SetsOption_AndDefaultsToNoLimit()
    {
        await using IKafkaProducer<string, string> limited = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMaxBufferedRecords(1000)
            .Build();
        await using IKafkaProducer<string, string> unlimited = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(GetOptions(limited).MaxBufferedRecords).IsEqualTo(1000);
        await Assert.That(GetOptions(unlimited).MaxBufferedRecords).IsEqualTo(0);
    }

    [Test]
    public async Task Unset_DoesNotCountRecords()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 0));

        for (int i = 0; i < 10; i++)
        {
            await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        }

        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task LimitReached_AppendsWait_AndResumeInFifoOrder_WhenADeliveredBatchReleasesRecords()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 2));

        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(2);

        // BufferMemory has room; only the record count is full. Other partitions wait in order.
        ValueTask<bool> first = AppendAsync(accumulator, partition: 1);
        ValueTask<bool> second = AppendAsync(accumulator, partition: 2);
        ValueTask<bool> third = AppendAsync(accumulator, partition: 3);
        await Assert.That(first.IsCompleted).IsFalse();
        await Assert.That(second.IsCompleted).IsFalse();
        await Assert.That(third.IsCompleted).IsFalse();
        await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(3);

        // Delivering the two-record batch frees two slots: the first two waiters, not the third.
        await CompleteBatchesAsync(accumulator, partitions: [0]);
        await Assert.That(await first.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(await second.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(third.IsCompleted).IsFalse();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(2);

        await CompleteBatchesAsync(accumulator, partitions: [1]);
        await Assert.That(await third.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();

        await CompleteBatchesAsync(accumulator, partitions: [2, 3]);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task LimitReached_WaitTimesOutAfterMaxBlock_NamingTheRecordLimit()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 1, maxBlockMs: 200));

        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        ValueTask<bool> waiting = AppendAsync(accumulator, partition: 1);

        KafkaTimeoutException? exception = await Assert.That(async () => await waiting).Throws<KafkaTimeoutException>();
        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.MaxBlock);
        await Assert.That(exception.Message).Contains("buffered records: 1/1 (MaxBufferedRecords is full)");
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
    }

    [Test]
    public async Task LimitReached_CancellationBeforeAppend_PreventsTheAppend()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 1));
        using var cts = new CancellationTokenSource();

        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        long bytesOfFirstRecord = accumulator.BufferedBytes;
        ValueTask<bool> waiting = AppendAsync(accumulator, partition: 1, cancellationToken: cts.Token);
        await Assert.That(waiting.IsCompleted).IsFalse();

        await cts.CancelAsync();
        await Assert.That(async () => await waiting).Throws<OperationCanceledException>();

        // The cancelled record never reserved a slot or bytes, and is not appended once one frees.
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(bytesOfFirstRecord);
        await CompleteBatchesAsync(accumulator, partitions: [0]);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.TryGetBatch(Topic, 1, out _)).IsFalse();
    }

    [Test]
    public async Task FailedBatch_ReleasesItsRecords()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 2));

        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        ValueTask<bool> waiting = AppendAsync(accumulator, partition: 1);
        await Assert.That(waiting.IsCompleted).IsFalse();

        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(new TopicPartition(Topic, 0), out ReadyBatch? batch)).IsTrue();
        accumulator.ReleaseBatchMemory(batch!);
        batch!.Fail(new KafkaException(ErrorCode.UnknownServerError, "test failure"));
        accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReturnReadyBatch(batch);

        await Assert.That(await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);

        await CompleteBatchesAsync(accumulator, partitions: [1]);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
    }

    [Test]
    public async Task BytesReleasedAfterSocketWrite_KeepRecordsCounted_UntilTheBatchIsDelivered()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 1));

        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        ValueTask<bool> waiting = AppendAsync(accumulator, partition: 1);
        await Assert.That(waiting.IsCompleted).IsFalse();

        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(new TopicPartition(Topic, 0), out ReadyBatch? batch)).IsTrue();

        // The pipelined send releases the bytes once the request is on the socket, and again
        // on a retry's write; the record may still be retried or lost, so its slot stays held.
        accumulator.ReleaseBatchBytesAfterWrite(batch!);
        accumulator.ReleaseBatchBytesAfterWrite(batch!);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);
        await Assert.That(waiting.IsCompleted).IsFalse();

        // Delivery releases the slot exactly once.
        CompleteAndReturn(accumulator, batch!);
        await Assert.That(await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);

        await CompleteBatchesAsync(accumulator, partitions: [1]);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task TerminalReleaseRacingTheSocketWriteByteRelease_ReleasesTheRecordsExactlyOnce()
    {
        // A terminal cleanup (delivery, failure, purge) can run while the send loop is still
        // releasing the batch's bytes after its TCP write. Whichever order the two take, the
        // batch's record slot must be released exactly once: a claim that fails while the byte
        // release runs must retry once that release leaves the slots held.
        const int iterations = 2_000;
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 1));
        using var barrier = new Barrier(2);

        for (int i = 0; i < iterations; i++)
        {
            await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
            await AccumulatorTestHelpers.SealAllAsync(accumulator);
            await Assert.That(accumulator.TryDrainBatch(new TopicPartition(Topic, 0), out ReadyBatch? batch)).IsTrue();

            var writer = new Thread(() =>
            {
                barrier.SignalAndWait();
                accumulator.ReleaseBatchBytesAfterWrite(batch!);
            });
            writer.Start();
            barrier.SignalAndWait();
            accumulator.ReleaseBatchMemory(batch!);
            writer.Join();

            if (accumulator.BufferedRecords != 0)
            {
                Assert.Fail($"Iteration {i}: {accumulator.BufferedRecords} record slot(s) left held after the batch was released.");
            }

            batch!.CompleteSend(0, DateTimeOffset.UnixEpoch);
            accumulator.OnBatchExitsPipeline(batch);
            accumulator.ReturnReadyBatch(batch);
        }

        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task StaleOrphanSweepRelease_LeavesTheRecycledBatchsHeldRecords()
    {
        // The orphan sweep fails a batch, then releases it. If the sender returns the batch in
        // between and the pool hands the object to a new batch whose bytes were released after
        // its socket write, the sweep must not release the new batch's held slots early.
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 1));

        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(new TopicPartition(Topic, 0), out ReadyBatch? stale)).IsTrue();
        int staleGeneration = stale!.Generation;
        CompleteAndReturn(accumulator, stale);

        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(new TopicPartition(Topic, 0), out ReadyBatch? recycled)).IsTrue();
        await Assert.That(recycled).IsSameReferenceAs(stale);
        accumulator.ReleaseBatchBytesAfterWrite(recycled!);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);

        MethodInfo failAndRelease = typeof(RecordAccumulator).GetMethod("FailAndRelease", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find RecordAccumulator.FailAndRelease");
        var timeout = new KafkaTimeoutException(TimeoutKind.Delivery, TimeSpan.Zero, TimeSpan.Zero, "stale sweep");
        bool released = (bool)failAndRelease.Invoke(accumulator, [stale, timeout, staleGeneration])!;

        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);
        await Assert.That(released).IsFalse();

        accumulator.ReleaseBatchMemory(recycled!);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        accumulator.OnBatchExitsPipeline(recycled!);
        accumulator.ReturnReadyBatch(recycled!);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task RecordFailingBeforeAppend_ReleasesItsRecord()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 1));
        accumulator.AfterRentBatchForTest = static () => throw new InvalidOperationException("injected");

        await Assert.That(async () => await AppendAsync(accumulator, partition: 0)).Throws<InvalidOperationException>();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);

        // The only slot is free again: the next record appends without waiting.
        accumulator.AfterRentBatchForTest = null;
        ValueTask<bool> next = AppendAsync(accumulator, partition: 0);
        await Assert.That(next.IsCompleted).IsTrue();
        await Assert.That(await next).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task BatchCompletionFailure_ReleasesItsRecords()
    {
        bool failCompletion = true;
        await using var accumulator = new RecordAccumulator(
            CreateOptions(maxBufferedRecords: 2),
            onBatchComplete: (_, _) =>
            {
                if (failCompletion)
                {
                    throw new InvalidOperationException("injected batch completion failure");
                }
            });

        await Assert.That(await AppendAsync(accumulator, partition: 0, partitionCount: 2)).IsTrue();
        await Assert.That(await AppendAsync(accumulator, partition: 0, partitionCount: 2)).IsTrue();
        ValueTask<bool> waiting = AppendAsync(accumulator, partition: 1, partitionCount: 2);
        await Assert.That(waiting.IsCompleted).IsFalse();

        // Sealing the batch fails in completion: its records fail and give back their slots.
        try
        {
            await AccumulatorTestHelpers.SealAllAsync(accumulator);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TargetInvocationException)
        {
        }

        failCompletion = false;
        await Assert.That(await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);

        await CompleteBatchesAsync(accumulator, partitions: [1]);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task ArenaDebtRequeue_ReleasesTheRequeuedRecord()
    {
        const int PartitionCount = 64;
        ProducerOptions options = CreateOptions(maxBufferedRecords: 2, arenaCapacity: ArenaCapacityForDebtTest);
        await using var accumulator = new RecordAccumulator(options);

        // One batch in flight: its completion can free an arena.
        await Assert.That(await AppendAsync(accumulator, partition: 0, partitionCount: PartitionCount)).IsTrue();
        await AccumulatorTestHelpers.SealAllAsync(accumulator);

        // The next batch cannot get an arena: the record moves its bytes into the arena debt and
        // is queued again. It must not keep its record slot while it waits.
        SetArenaCapacity(options, int.MaxValue);
        ValueTask<bool> waiting = AppendAsync(accumulator, partition: 1, partitionCount: PartitionCount);
        await Assert.That(waiting.IsCompleted).IsFalse();
        await Assert.That(accumulator.ArenaDebtBytes).IsGreaterThan(0);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);

        ValueTask<bool> queuedBehind = AppendAsync(accumulator, partition: 2, partitionCount: PartitionCount);
        await Assert.That(queuedBehind.IsCompleted).IsFalse();

        // The in-flight batch frees its arena and its slot: both waiters fit in the two slots.
        SetArenaCapacity(options, ArenaCapacityForDebtTest);
        await CompleteBatchesAsync(accumulator, partitions: [0]);
        await Assert.That(await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(await queuedBehind.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(2);

        await CompleteBatchesAsync(accumulator, partitions: [1, 2]);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.ArenaDebtBytes).IsEqualTo(0);
    }

    [Test]
    public async Task BatchSplit_KeepsTheRecordCount_AndChildrenReleaseIt()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 4, batchSize: 1000));
        var topicPartition = new TopicPartition(Topic, 0);

        for (int i = 0; i < 4; i++)
        {
            await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        }

        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(accumulator.TryDrainBatch(topicPartition, out ReadyBatch? source)).IsTrue();

        // The first split re-enqueues one child; splitting that child halves it into two.
        await Assert.That(accumulator.SplitAndReenqueue(source!, source!.Generation)).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(4);
        await Assert.That(accumulator.TryDrainBatch(topicPartition, out ReadyBatch? child)).IsTrue();
        await Assert.That(accumulator.SplitAndReenqueue(child!, child!.Generation)).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(4);

        var childRecordCounts = new List<int>();
        while (accumulator.TryDrainBatch(topicPartition, out ReadyBatch? grandchild))
        {
            childRecordCounts.Add(grandchild.RecordCount);
            CompleteAndReturn(accumulator, grandchild);
        }

        await Assert.That(childRecordCounts.Sum()).IsEqualTo(4);
        await Assert.That(childRecordCounts.Count).IsGreaterThan(1);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task Purge_ReleasesRecordsOfOpenAndQueuedBatches()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 3));

        // A sealed batch queued for sending, and an open batch.
        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        await Assert.That(await AppendAsync(accumulator, partition: 1)).IsTrue();
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(3);

        accumulator.Purge(PurgeOptions.Queue, new ProduceException(ProduceErrorKind.Purged, "purged"));

        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        for (int i = 0; i < 3; i++)
        {
            ValueTask<bool> append = AppendAsync(accumulator, partition: 2);
            await Assert.That(append.IsCompleted).IsTrue();
            await Assert.That(await append).IsTrue();
        }

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
    }

    [Test]
    public async Task LimitReached_FailedReservations_NeverPublishACountAboveTheLimit()
    {
        // A failed reservation that briefly counted itself would hide a freed slot from a
        // concurrent release's drain, and its rollback does not drain again, so a queued
        // append would wait until MaxBlock with an empty buffer.
        await using var accumulator = new RecordAccumulator(CreateOptions(maxBufferedRecords: 1));
        await Assert.That(accumulator.TryReserveMemoryForTest(100)).IsTrue();

        using var stop = new CancellationTokenSource();
        Task[] reservers = new Task[Math.Max(2, Environment.ProcessorCount - 1)];
        int failedReservations = 0;
        for (int i = 0; i < reservers.Length; i++)
        {
            reservers[i] = Task.Factory.StartNew(
                () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        if (accumulator.TryReserveMemoryForTest(100))
                        {
                            throw new InvalidOperationException("Reserved a record slot above MaxBufferedRecords.");
                        }

                        Interlocked.Increment(ref failedReservations);
                    }
                },
                TaskCreationOptions.LongRunning);
        }

        long highestObserved = 0;
        do
        {
            highestObserved = Math.Max(highestObserved, accumulator.BufferedRecords);
        }
        while (Volatile.Read(ref failedReservations) < 200_000);

        await stop.CancelAsync();
        await Task.WhenAll(reservers);

        await Assert.That(highestObserved).IsEqualTo(1);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(1);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(100);
    }

    [Test]
    public async Task ReleaseDrainingWhileAFailedReservationIsCharged_DoesNotStrandTheQueuedAppend()
    {
        // A failed reservation charges its bytes until it rolls them back. A release that drains
        // in that window cannot fit a queued append that fits once the charge is gone. The failed
        // append then queues behind it and must drain again, or the queued append waits until
        // MaxBlock although the buffer has room.
        await using var accumulator = new RecordAccumulator(
            CreateOptions(maxBufferedRecords: 1, batchSize: 4_096, bufferMemory: 10_000));

        await Assert.That(await AppendAsync(accumulator, partition: 0)).IsTrue();
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        ValueTask<bool> queued = AppendAsync(accumulator, partition: 1, valueLength: 2_000);
        await Assert.That(queued.IsCompleted).IsFalse();

        bool releasedDuringCharge = false;
        accumulator.BeforeFailedReservationRollbackForTest = () =>
        {
            if (releasedDuringCharge)
            {
                return;
            }

            // The failing 9,000-byte record is still charged, so this release's drain cannot fit
            // the queued 2,000-byte record.
            releasedDuringCharge = true;
            while (accumulator.TryDrainBatch(new TopicPartition(Topic, 0), out ReadyBatch? batch))
            {
                CompleteAndReturn(accumulator, batch);
            }

            if (queued.IsCompleted)
            {
                throw new InvalidOperationException("The release admitted the queued record despite the charge.");
            }
        };
        ValueTask<bool> failedFirst = AppendAsync(accumulator, partition: 2, valueLength: 9_000);
        accumulator.BeforeFailedReservationRollbackForTest = null;

        await Assert.That(releasedDuringCharge).IsTrue();
        await Assert.That(await queued.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(failedFirst.IsCompleted).IsFalse();

        await CompleteBatchesAsync(accumulator, partitions: [1]);
        await Assert.That(await failedFirst.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await CompleteBatchesAsync(accumulator, partitions: [2]);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task ReleaseDrainingWhileALargerFailedReservationIsCharged_DoesNotStrandASmallerQueuedAppend()
    {
        // As above, but the failed append is larger than the queued one: after its rollback the
        // queued 2,000-byte record fits while the failed 9,000-byte record does not. The enqueue
        // re-check must drain for the queued record, not only when the new record fits.
        await using var accumulator = new RecordAccumulator(
            CreateOptions(maxBufferedRecords: 2, batchSize: 4_096, bufferMemory: 10_000));

        await Assert.That(await AppendAsync(accumulator, partition: 0, valueLength: 1_000)).IsTrue();
        await Assert.That(await AppendAsync(accumulator, partition: 3, valueLength: 5_000)).IsTrue();
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        ValueTask<bool> queued = AppendAsync(accumulator, partition: 1, valueLength: 2_000);
        await Assert.That(queued.IsCompleted).IsFalse();

        bool releasedDuringCharge = false;
        accumulator.BeforeFailedReservationRollbackForTest = () =>
        {
            if (releasedDuringCharge)
            {
                return;
            }

            // The failing 9,000-byte record is still charged, so this release's drain cannot fit
            // the queued 2,000-byte record.
            releasedDuringCharge = true;
            while (accumulator.TryDrainBatch(new TopicPartition(Topic, 0), out ReadyBatch? batch))
            {
                CompleteAndReturn(accumulator, batch);
            }

            if (queued.IsCompleted)
            {
                throw new InvalidOperationException("The release admitted the queued record despite the charge.");
            }
        };
        ValueTask<bool> failedFirst = AppendAsync(accumulator, partition: 2, valueLength: 9_000);
        accumulator.BeforeFailedReservationRollbackForTest = null;

        await Assert.That(releasedDuringCharge).IsTrue();
        await Assert.That(await queued.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(failedFirst.IsCompleted).IsFalse();

        await CompleteBatchesAsync(accumulator, partitions: [1, 3]);
        await Assert.That(await failedFirst.AsTask().WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await CompleteBatchesAsync(accumulator, partitions: [2]);
        await Assert.That(accumulator.BufferedRecords).IsEqualTo(0);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
    }

    private static ValueTask<bool> AppendAsync(
        RecordAccumulator accumulator,
        int partition,
        int partitionCount = 1,
        int valueLength = 0,
        CancellationToken cancellationToken = default)
    {
        PooledMemory value = valueLength == 0
            ? PooledMemory.Null
            : new PooledMemory(ArrayPool<byte>.Shared.Rent(valueLength), valueLength);
        return accumulator.AppendAsync(
            Topic,
            partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            value,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            cancellationToken,
            partitionCount);
    }

    /// <summary>
    /// Seals every open batch, then completes the sealed batches of the given partitions the way
    /// the sender does: release BufferMemory, acknowledge, leave the pipeline, recycle.
    /// </summary>
    private static async Task CompleteBatchesAsync(RecordAccumulator accumulator, int[] partitions)
    {
        await AccumulatorTestHelpers.SealAllAsync(accumulator);
        foreach (int partition in partitions)
        {
            while (accumulator.TryDrainBatch(new TopicPartition(Topic, partition), out ReadyBatch? batch))
            {
                CompleteAndReturn(accumulator, batch);
            }
        }
    }

    private static void CompleteAndReturn(RecordAccumulator accumulator, ReadyBatch batch)
    {
        accumulator.ReleaseBatchMemory(batch);
        batch.CompleteSend(0, DateTimeOffset.UnixEpoch);
        accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReturnReadyBatch(batch);
    }

    private static void SetArenaCapacity(ProducerOptions options, int arenaCapacity)
    {
        typeof(ProducerOptions).GetProperty(nameof(ProducerOptions.ArenaCapacity))!.SetValue(options, arenaCapacity);
    }

    private static ProducerOptions GetOptions(IKafkaProducer<string, string> producer)
    {
        FieldInfo field = producer.GetType().GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find _options on {producer.GetType()}");
        return (ProducerOptions)field.GetValue(producer)!;
    }
}
