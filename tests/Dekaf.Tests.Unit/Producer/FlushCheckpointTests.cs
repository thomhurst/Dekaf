using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// FlushAsync waits for a checkpoint, not for global quiescence (#3386): it completes once
/// every batch in the pipeline at its checkpoint has left, even while newer batches from
/// concurrent producers stay in flight.
/// </summary>
public sealed class FlushCheckpointTests
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(10);

    [Test]
    public async Task FlushAsync_CompletesAtCheckpoint_WhileNewerBatchStaysInFlight()
    {
        const string Topic = "flush-checkpoint";
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        ReadyBatch? flushedBatch = null;
        ReadyBatch? newerBatch = null;

        try
        {
            PooledValueTaskSource<RecordMetadata> beforeFlush = pool.Rent();
            ValueTask<RecordMetadata> beforeFlushTask = beforeFlush.Task;
            await Assert.That(accumulator.TryAppendWithCompletion(
                Topic,
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                beforeFlush)).IsTrue();

            var checkpointCaptured = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            accumulator.AfterFlushCheckpointCapturedForTest = checkpoint => checkpointCaptured.TrySetResult(checkpoint);

            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();
            long flushCheckpoint = await checkpointCaptured.Task.WaitAsync(s_bound);

            // Concurrent production after the checkpoint: a newer batch enters the pipeline.
            await Assert.That(await AccumulatorTestHelpers.AppendNullRecordAsync(
                accumulator, Topic, partition: 1, partitionCount: 2)).IsTrue();
            await AccumulatorTestHelpers.SealAllAsync(accumulator);

            flushedBatch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
            newerBatch = await DrainAsync(accumulator, new TopicPartition(Topic, 1));

            await Assert.That(accumulator.IsFlushCheckpointReached(flushCheckpoint)).IsFalse();
            await Assert.That(flushTask.IsCompleted).IsFalse();

            CompleteAndReturn(accumulator, flushedBatch, baseOffset: 0);
            flushedBatch = null;

            // Before #3386 this waited for the newer batch too, so it never completed while
            // production continued.
            await flushTask.WaitAsync(s_bound);
            await Assert.That((await beforeFlushTask).Offset).IsEqualTo(0);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(1)
                .Because("the batch produced after the checkpoint is still in flight");
        }
        finally
        {
            accumulator.AfterFlushCheckpointCapturedForTest = null;
            if (flushedBatch is not null)
            {
                CompleteAndReturn(accumulator, flushedBatch, baseOffset: 0);
            }

            if (newerBatch is not null)
            {
                CompleteAndReturn(accumulator, newerBatch, baseOffset: 1);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_CompletesUnderContinuousConcurrentProduction()
    {
        const string Topic = "flush-checkpoint-continuous";
        const int PartitionCount = 3;
        const int RecordsBeforeFlush = 9;
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        using var stop = new CancellationTokenSource();
        Task? producer = null;
        Task<Queue<ReadyBatch>>? sender = null;
        long nextOffset = 0;

        try
        {
            var beforeFlush = new ValueTask<RecordMetadata>[RecordsBeforeFlush];
            for (int i = 0; i < RecordsBeforeFlush; i++)
            {
                PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
                beforeFlush[i] = completion.Task;
                await Assert.That(accumulator.TryAppendWithCompletion(
                    Topic,
                    partition: i % PartitionCount,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    PooledMemory.Null,
                    PooledMemory.Null,
                    headers: null,
                    headerCount: 0,
                    completion)).IsTrue();
            }

            // One thread produces continuously to several partitions.
            producer = Task.Run(async () =>
            {
                int partition = 0;
                while (!stop.IsCancellationRequested)
                {
                    await AccumulatorTestHelpers.AppendNullRecordAsync(
                        accumulator, Topic, partition, PartitionCount);
                    partition = (partition + 1) % PartitionCount;
                }
            });

            // A sender stand-in that always keeps its newest drained batch in flight, so the
            // pipeline never goes quiet while the producer runs. It completes older batches.
            sender = Task.Run(() =>
            {
                var inFlight = new Queue<ReadyBatch>();
                while (!stop.IsCancellationRequested)
                {
                    if (!accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
                    {
                        Thread.Yield();
                        continue;
                    }

                    inFlight.Enqueue(batch);
                    while (inFlight.Count > 1)
                    {
                        ReadyBatch completed = inFlight.Dequeue();
                        CompleteAndReturn(accumulator, completed, Interlocked.Add(ref nextOffset, completed.RecordCount));
                    }
                }

                return inFlight;
            });

            await TestWait.UntilAsync(() => accumulator.InFlightBatchCount > 0, s_bound);

            await accumulator.FlushAsync(CancellationToken.None).AsTask().WaitAsync(s_bound);

            for (int i = 0; i < RecordsBeforeFlush; i++)
            {
                await Assert.That(beforeFlush[i].IsCompletedSuccessfully).IsTrue()
                    .Because("every record appended before the flush started is delivered when it returns");
                _ = await beforeFlush[i];
            }

            await Assert.That(accumulator.InFlightBatchCount).IsGreaterThan(0)
                .Because("the flush returned while concurrent production kept batches in flight");
        }
        finally
        {
            stop.Cancel();
            if (producer is not null)
            {
                await producer;
            }

            if (sender is not null)
            {
                foreach (ReadyBatch batch in await sender)
                {
                    CompleteAndReturn(accumulator, batch, Interlocked.Add(ref nextOffset, batch.RecordCount));
                }
            }

            await AccumulatorTestHelpers.SealAllAsync(accumulator);
            while (accumulator.TryDrainBatch(out ReadyBatch? remaining))
            {
                CompleteAndReturn(accumulator, remaining, Interlocked.Add(ref nextOffset, remaining.RecordCount));
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_WaitsForRecordHandedToAppendWorker()
    {
        // A backpressured ProduceAsync returns once its record is queued for an append worker,
        // before the record is appended. The flush must still cover it.
        const string Topic = "flush-checkpoint-handoff";
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        using var workerCts = new CancellationTokenSource();
        accumulator.StartAppendWorkers(workerCts.Token);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        using var releaseWorker = new ManualResetEventSlim(false);
        var workerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accumulator.BeforeAppendWorkerAppendForTest = () =>
        {
            workerEntered.TrySetResult();
            releaseWorker.Wait(s_bound);
        };
        ReadyBatch? batch = null;

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> handedOff = completion.Task;
            accumulator.EnqueueAppend(
                Topic,
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completion,
                CancellationToken.None);
            await workerEntered.Task.WaitAsync(s_bound);

            // Nothing is unsealed or in flight yet: before the handoff wait this took the
            // flush fast path and returned while the record was still queued.
            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();
            await Assert.That(flushTask.IsCompleted).IsFalse();

            releaseWorker.Set();
            batch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
            await Assert.That(flushTask.IsCompleted).IsFalse();

            CompleteAndReturn(accumulator, batch, baseOffset: 0);
            batch = null;

            await flushTask.WaitAsync(s_bound);
            await Assert.That((await handedOff).Offset).IsEqualTo(0);
        }
        finally
        {
            releaseWorker.Set();
            accumulator.BeforeAppendWorkerAppendForTest = null;
            if (batch is not null)
            {
                CompleteAndReturn(accumulator, batch, baseOffset: 0);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_IgnoresHandoffToLaterWorkerAfterFlushStarted()
    {
        // The flush waits for append workers one at a time. A record handed to a later worker
        // after the flush started must not join its checkpoint while it waits on an earlier one.
        const string Topic = "flush-checkpoint-handoff-later-worker";
        var accumulator = new RecordAccumulator(CreateOptions());
        Skip.When(accumulator.AppendWorkerCountForTest < 2, "needs at least two append workers");
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        using var workerCts = new CancellationTokenSource();
        accumulator.StartAppendWorkers(workerCts.Token);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        using var releaseFirst = new ManualResetEventSlim(false);
        using var releaseLater = new ManualResetEventSlim(false);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entries = 0;
        accumulator.BeforeAppendWorkerAppendForTest = () =>
        {
            // Blocks longer than Bound so the flush below cannot finish by outwaiting it.
            if (Interlocked.Increment(ref entries) == 1)
            {
                firstEntered.TrySetResult();
                releaseFirst.Wait(s_bound * 3);
            }
            else
            {
                laterEntered.TrySetResult();
                releaseLater.Wait(s_bound * 3);
            }
        };
        ReadyBatch? firstBatch = null;
        ReadyBatch? laterBatch = null;

        try
        {
            // Partition p goes to worker p % count, so partitions 0 and 1 use workers 0 and 1.
            PooledValueTaskSource<RecordMetadata> first = pool.Rent();
            ValueTask<RecordMetadata> firstTask = first.Task;
            EnqueueNullRecord(accumulator, Topic, partition: 0, first);
            await firstEntered.Task.WaitAsync(s_bound);

            // FlushAsync runs synchronously up to its first wait, so it has taken its snapshot
            // when it returns; it is now waiting for worker 0.
            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();
            await Assert.That(flushTask.IsCompleted).IsFalse();

            PooledValueTaskSource<RecordMetadata> later = pool.Rent();
            ValueTask<RecordMetadata> laterTask = later.Task;
            EnqueueNullRecord(accumulator, Topic, partition: 1, later);
            await laterEntered.Task.WaitAsync(s_bound);

            releaseFirst.Set();
            firstBatch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
            CompleteAndReturn(accumulator, firstBatch, baseOffset: 0);
            firstBatch = null;

            // Before the fix the flush read worker 1's sequence only after worker 0 caught up,
            // so it also waited for the record handed off after it started.
            await flushTask.WaitAsync(s_bound);
            await Assert.That((await firstTask).Offset).IsEqualTo(0);
            await Assert.That(laterTask.IsCompleted).IsFalse()
                .Because("the record handed off after the flush started is still in its worker");

            releaseLater.Set();
            await TestWait.UntilAsync(() => accumulator.UnsealedBatchCount > 0, s_bound);
            await AccumulatorTestHelpers.SealAllAsync(accumulator);
            laterBatch = await DrainAsync(accumulator, new TopicPartition(Topic, 1));
            CompleteAndReturn(accumulator, laterBatch, baseOffset: 0);
            laterBatch = null;
            await Assert.That((await laterTask).Offset).IsEqualTo(0);
        }
        finally
        {
            releaseFirst.Set();
            releaseLater.Set();
            accumulator.BeforeAppendWorkerAppendForTest = null;
            if (firstBatch is not null)
            {
                CompleteAndReturn(accumulator, firstBatch, baseOffset: 0);
            }

            if (laterBatch is not null)
            {
                CompleteAndReturn(accumulator, laterBatch, baseOffset: 0);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_SealsOpenBatchWhileAppendWorkerWaitsForBufferMemory()
    {
        // An open batch holds all of BufferMemory and a handed-off record waits in its append
        // worker for that memory. Only the open batch's delivery releases it, so the flush must
        // seal that batch before waiting for the worker; otherwise both wait until linger expires.
        const string Topic = "flush-checkpoint-handoff-memory";
        int recordSize = PartitionBatch.EstimateRecordSize(0, 0, null, 0);
        var accumulator = new RecordAccumulator(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "flush-checkpoint-tests",
            BufferMemory = (ulong)recordSize,
            MaxBlockMs = 60_000,
            BatchSize = 100,
            LingerMs = 60_000
        });
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        using var workerCts = new CancellationTokenSource();
        accumulator.StartAppendWorkers(workerCts.Token);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        ReadyBatch? batch = null;
        long nextOffset = 0;

        try
        {
            PooledValueTaskSource<RecordMetadata> first = pool.Rent();
            ValueTask<RecordMetadata> firstTask = first.Task;
            await Assert.That(accumulator.TryAppendWithCompletion(
                Topic,
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                first)).IsTrue();

            PooledValueTaskSource<RecordMetadata> handoff = pool.Rent();
            ValueTask<RecordMetadata> handoffTask = handoff.Task;
            accumulator.EnqueueAppend(
                Topic,
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                handoff,
                CancellationToken.None);
            await TestWait.UntilAsync(() => accumulator.PendingAppendCountForTest > 0, s_bound);

            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();

            // Before the fix the flush waited for the worker without sealing, so this batch
            // stayed open (linger is 60 s) and never drained.
            batch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
            await Assert.That(batch.RecordCount).IsEqualTo(1);
            CompleteAndReturn(accumulator, batch, nextOffset++);
            batch = null;

            // The released memory lets the worker append; the flush then seals that batch too.
            batch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
            await Assert.That(flushTask.IsCompleted).IsFalse();
            CompleteAndReturn(accumulator, batch, nextOffset++);
            batch = null;

            await flushTask.WaitAsync(s_bound);
            await Assert.That((await firstTask).Offset).IsEqualTo(0);
            await Assert.That((await handoffTask).Offset).IsEqualTo(1);
        }
        finally
        {
            if (batch is not null)
            {
                CompleteAndReturn(accumulator, batch, nextOffset);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushCheckpoint_CoversBatchAsSoonAsItIsCountedInFlight()
    {
        // FlushAsync decides to drain the pipeline from the in-flight count, then captures its
        // checkpoint. A batch the count already includes must be covered by that checkpoint;
        // before the fix the count was incremented before the batch got its entry sequence.
        const string Topic = "flush-checkpoint-counted";
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        long countSeen = -1L;
        bool checkpointReached = true;
        accumulator.AfterBatchCountedInFlightForTest = () =>
        {
            countSeen = accumulator.InFlightBatchCount;
            checkpointReached = accumulator.IsFlushCheckpointReached(accumulator.CaptureFlushCheckpointForTest());
        };
        ReadyBatch? batch = null;

        try
        {
            await Assert.That(await AccumulatorTestHelpers.AppendNullRecordAsync(
                accumulator, Topic, partition: 0, partitionCount: 1)).IsTrue();
            await AccumulatorTestHelpers.SealAllAsync(accumulator);
            accumulator.AfterBatchCountedInFlightForTest = null;

            await Assert.That(countSeen).IsEqualTo(1);
            await Assert.That(checkpointReached).IsFalse()
                .Because("a checkpoint captured once the batch is counted must wait for it");

            batch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
        }
        finally
        {
            accumulator.AfterBatchCountedInFlightForTest = null;
            if (batch is not null)
            {
                CompleteAndReturn(accumulator, batch, baseOffset: 0);
            }

            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_WaitsForHandoffQueuedBeforeAppendWorkerTasksArePublished()
    {
        // The first EnqueueAppend sets the started flag before it publishes the worker tasks.
        // Another producer can queue a record in that window and return; a flush that starts
        // then must still wait for the record.
        const string Topic = "flush-checkpoint-handoff-startup";
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        using var workerCts = new CancellationTokenSource();
        accumulator.StartAppendWorkers(workerCts.Token);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> starter = pool.Rent();
        ValueTask<RecordMetadata> starterTask = starter.Task;
        PooledValueTaskSource<RecordMetadata> concurrent = pool.Rent();
        ValueTask<RecordMetadata> concurrentTask = concurrent.Task;
        Task? flushTask = null;
        bool flushCompletedBeforePublish = true;
        accumulator.BeforeAppendWorkerTasksPublishedForTest = () =>
        {
            accumulator.BeforeAppendWorkerTasksPublishedForTest = null;
            EnqueueNullRecord(accumulator, Topic, partition: 0, concurrent);
            flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();
            flushCompletedBeforePublish = flushTask.IsCompleted;
        };
        long nextOffset = 0L;

        try
        {
            EnqueueNullRecord(accumulator, Topic, partition: 0, starter);

            await Assert.That(flushTask).IsNotNull();
            await Assert.That(flushCompletedBeforePublish).IsFalse()
                .Because("the flush started after the concurrent record was queued");

            // Deliver what the flush seals until it completes. Its completion is asynchronous,
            // so wait for either instead of expecting another batch after each delivery.
            var topicPartition = new TopicPartition(Topic, 0);
            while (!flushTask!.IsCompleted)
            {
                ReadyBatch? batch = null;
                await TestWait.UntilAsync(
                    () => flushTask.IsCompleted || accumulator.TryDrainBatch(topicPartition, out batch), s_bound);
                if (batch is null)
                {
                    continue;
                }

                int recordCount = batch.RecordCount;
                CompleteAndReturn(accumulator, batch, nextOffset);
                nextOffset += recordCount;
            }

            await flushTask.WaitAsync(s_bound);
            await Assert.That(concurrentTask.IsCompletedSuccessfully).IsTrue()
                .Because("the flush covers the record queued before it started");
            _ = await concurrentTask;

            if (!starterTask.IsCompleted)
            {
                await TestWait.UntilAsync(() => accumulator.UnsealedBatchCount > 0, s_bound);
                await AccumulatorTestHelpers.SealAllAsync(accumulator);
                ReadyBatch last = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
                CompleteAndReturn(accumulator, last, nextOffset);
            }

            _ = await starterTask;
        }
        finally
        {
            accumulator.BeforeAppendWorkerTasksPublishedForTest = null;
            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_FastPath_CoversHandoffAppendedDuringItsChecks()
    {
        // The worker appends a handed-off record into a new open batch while the flush fast
        // path is between its reads. Reading the worker backlog first still sees the record:
        // either as backlog or, afterwards, as an open batch. Reading the batch state first
        // saw neither and returned while the record stayed unsealed.
        const string Topic = "flush-checkpoint-fast-path";
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        using var workerCts = new CancellationTokenSource();
        accumulator.StartAppendWorkers(workerCts.Token);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        using var releaseWorker = new ManualResetEventSlim(false);
        var workerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accumulator.BeforeAppendWorkerAppendForTest = () =>
        {
            workerEntered.TrySetResult();
            releaseWorker.Wait(s_bound);
        };
        bool appendedBetweenChecks = false;
        accumulator.AfterFlushAppendWorkerBacklogCheckedForTest = () =>
        {
            accumulator.AfterFlushAppendWorkerBacklogCheckedForTest = null;
            releaseWorker.Set();
            appendedBetweenChecks = SpinWait.SpinUntil(() => accumulator.UnsealedBatchCount > 0, s_bound);
        };
        ReadyBatch? batch = null;

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> handedOff = completion.Task;
            EnqueueNullRecord(accumulator, Topic, partition: 0, completion);
            await workerEntered.Task.WaitAsync(s_bound);

            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();
            await Assert.That(appendedBetweenChecks).IsTrue();
            await Assert.That(flushTask.IsCompleted).IsFalse()
                .Because("the record was handed off before the flush started");

            batch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
            CompleteAndReturn(accumulator, batch, baseOffset: 0);
            batch = null;

            await flushTask.WaitAsync(s_bound);
            await Assert.That((await handedOff).Offset).IsEqualTo(0);
        }
        finally
        {
            releaseWorker.Set();
            accumulator.BeforeAppendWorkerAppendForTest = null;
            accumulator.AfterFlushAppendWorkerBacklogCheckedForTest = null;
            if (batch is not null)
            {
                CompleteAndReturn(accumulator, batch, baseOffset: 0);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_FastPath_CoversBatchDetachedButNotYetInFlight()
    {
        // A sealing thread has detached the open batch (no longer counted as unsealed) and not
        // yet enqueued it (not yet counted in flight). The fast path must still see it; before
        // the fix it returned while the record stayed undelivered.
        const string Topic = "flush-checkpoint-rotating";
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        using var releaseEnqueue = new ManualResetEventSlim(false);
        var enqueueReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accumulator.BeforeCompletedBatchEnqueueForTest = () =>
        {
            accumulator.BeforeCompletedBatchEnqueueForTest = null;
            enqueueReached.TrySetResult();
            releaseEnqueue.Wait(s_bound);
        };
        Task? sealTask = null;
        ReadyBatch? batch = null;

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            ValueTask<RecordMetadata> beforeFlush = completion.Task;
            await Assert.That(accumulator.TryAppendWithCompletion(
                Topic,
                partition: 0,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PooledMemory.Null,
                PooledMemory.Null,
                headers: null,
                headerCount: 0,
                completion)).IsTrue();

            sealTask = Task.Factory.StartNew(
                () => AccumulatorTestHelpers.SealAllAsync(accumulator).AsTask().GetAwaiter().GetResult(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            await enqueueReached.Task.WaitAsync(s_bound);

            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.RotatingPartitionCountForTest).IsEqualTo(1);

            // The flush spins on the rotation gate before it returns, so let the rotation finish
            // once the flush has seen it. Releasing it only after FlushAsync returned would leave
            // the hook above to run out its bound (#4874).
            accumulator.BeforeFlushWaitsForRotationsForTest = () =>
            {
                accumulator.BeforeFlushWaitsForRotationsForTest = null;
                releaseEnqueue.Set();
            };
            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();
            await Assert.That(flushTask.IsCompleted).IsFalse()
                .Because("the detached batch holds a record appended before the flush started");
            await Assert.That(releaseEnqueue.IsSet).IsTrue()
                .Because("the flush waits for the rotation instead of taking its fast path");

            await sealTask.WaitAsync(s_bound);
            await Assert.That(accumulator.RotatingPartitionCountForTest).IsEqualTo(0);

            batch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
            await Assert.That(flushTask.IsCompleted).IsFalse();
            CompleteAndReturn(accumulator, batch, baseOffset: 0);
            batch = null;

            await flushTask.WaitAsync(s_bound);
            await Assert.That((await beforeFlush).Offset).IsEqualTo(0);
        }
        finally
        {
            releaseEnqueue.Set();
            accumulator.BeforeCompletedBatchEnqueueForTest = null;
            accumulator.BeforeFlushWaitsForRotationsForTest = null;
            if (sealTask is not null)
            {
                await sealTask.WaitAsync(s_bound);
            }

            if (batch is not null)
            {
                CompleteAndReturn(accumulator, batch, baseOffset: 0);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_WaitsForBatchMidRotationBeforePublishingFinalPartialBatch()
    {
        // An append has detached a full batch and not yet counted it in flight when the flush
        // starts. The flush must let that batch enter the pipeline and leave it before it seals
        // the partition's newer partial batch; before the fix the pre-seal checkpoint missed the
        // detached batch and the partial batch was published behind it.
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "flush-checkpoint-tests",
            BufferMemory = ulong.MaxValue,
            BatchSize = 30,
            LingerMs = 60_000
        };
        var accumulator = new RecordAccumulator(options);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var topicPartition = new TopicPartition("flush-checkpoint-mid-rotation", 0);
        byte[] value = new byte[16];
        using var releaseRotation = new ManualResetEventSlim(false);
        var rotationReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalCheckpointCaptured = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? rotatingAppend = null;
        Task? flushTask = null;
        ReadyBatch? olderBatch = null;
        ReadyBatch? finalBatch = null;

        bool Append(PooledValueTaskSource<RecordMetadata> completion)
        {
            return accumulator.TryAppendFromSpansWithCompletion(
                topicPartition.Topic,
                topicPartition.Partition,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completion);
        }

        try
        {
            PooledValueTaskSource<RecordMetadata> firstCompletion = pool.Rent();
            PooledValueTaskSource<RecordMetadata> secondCompletion = pool.Rent();
            ValueTask<RecordMetadata> firstTask = firstCompletion.Task;
            ValueTask<RecordMetadata> secondTask = secondCompletion.Task;
            await Assert.That(Append(firstCompletion)).IsTrue();

            // The second record does not fit: its append detaches and completes the first
            // batch, then stops before enqueueing it.
            accumulator.AfterTwoPhaseRotationCompletedForTest = () =>
            {
                accumulator.AfterTwoPhaseRotationCompletedForTest = null;
                rotationReached.TrySetResult();
                releaseRotation.Wait(s_bound);
            };
            rotatingAppend = Task.Factory.StartNew(
                () =>
                {
                    if (!Append(secondCompletion))
                    {
                        throw new InvalidOperationException("The rotating append was rejected.");
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            await rotationReached.Task.WaitAsync(s_bound);

            await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.RotatingPartitionCountForTest).IsEqualTo(1);

            accumulator.AfterFlushCheckpointCapturedForTest = checkpoint => finalCheckpointCaptured.TrySetResult(checkpoint);
            // The flush sees the rotation still holding its gate, then lets it finish: the first
            // batch enters the pipeline and the second record opens the partition's new partial
            // batch.
            accumulator.BeforeFlushWaitsForRotationsForTest = () =>
            {
                accumulator.BeforeFlushWaitsForRotationsForTest = null;
                releaseRotation.Set();
            };
            flushTask = Task.Factory.StartNew(
                () => accumulator.FlushAsync(CancellationToken.None).AsTask(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            await rotatingAppend.WaitAsync(s_bound);
            olderBatch = await DrainAsync(accumulator, topicPartition);

            // The flush now waits for the older batch at its pre-seal checkpoint.
            await TestWait.UntilAsync(() => accumulator.FlushCheckpointWakeSequenceForTest != long.MaxValue, s_bound);
            await Assert.That(finalCheckpointCaptured.Task.IsCompleted).IsFalse()
                .Because("the final partial batch is sealed only after the older batch leaves the pipeline");
            await Assert.That(accumulator.TryDrainBatch(topicPartition, out finalBatch)).IsFalse()
                .Because("the final partial batch must not be published while an older batch is in flight");
            await Assert.That(flushTask.IsCompleted).IsFalse();

            CompleteAndReturn(accumulator, olderBatch, baseOffset: 10);
            olderBatch = null;

            await finalCheckpointCaptured.Task.WaitAsync(s_bound);
            finalBatch = await DrainAsync(accumulator, topicPartition);
            await Assert.That(flushTask.IsCompleted).IsFalse();
            CompleteAndReturn(accumulator, finalBatch, baseOffset: 11);
            finalBatch = null;

            await flushTask.WaitAsync(s_bound);
            await Assert.That((await firstTask).Offset).IsEqualTo(10);
            await Assert.That((await secondTask).Offset).IsEqualTo(11);
        }
        finally
        {
            releaseRotation.Set();
            accumulator.AfterTwoPhaseRotationCompletedForTest = null;
            accumulator.BeforeFlushWaitsForRotationsForTest = null;
            accumulator.AfterFlushCheckpointCapturedForTest = null;
            if (rotatingAppend is not null)
            {
                await rotatingAppend.WaitAsync(s_bound);
            }

            if (olderBatch is not null)
            {
                CompleteAndReturn(accumulator, olderBatch, baseOffset: 10);
            }

            if (finalBatch is not null)
            {
                CompleteAndReturn(accumulator, finalBatch, baseOffset: 11);
            }

            await accumulator.DisposeAsync();
            // Disposal fails whatever the flush still waits for; observe it after a failure.
            if (flushTask is not null)
            {
                await flushTask.ContinueWith(
                    static _ =>
                    {
                    },
                    TaskScheduler.Default
                ).WaitAsync(s_bound);
            }

            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_Canceled_RetiresItsCheckpointRegistration()
    {
        // A flush canceled while waiting must not leave its checkpoint registered: a later
        // flush with a higher checkpoint could not register its own and would be woken early.
        const string Topic = "flush-checkpoint-canceled";
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        using var cts = new CancellationTokenSource();
        var checkpointCaptured = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        accumulator.AfterFlushCheckpointCapturedForTest = checkpoint => checkpointCaptured.TrySetResult(checkpoint);
        ReadyBatch? firstBatch = null;
        ReadyBatch? secondBatch = null;

        try
        {
            await Assert.That(await AccumulatorTestHelpers.AppendNullRecordAsync(
                accumulator, Topic, partition: 0, partitionCount: 2)).IsTrue();

            Task canceledFlush = accumulator.FlushAsync(cts.Token).AsTask();
            long firstCheckpoint = await checkpointCaptured.Task.WaitAsync(s_bound);
            accumulator.AfterFlushCheckpointCapturedForTest = null;
            await TestWait.UntilAsync(() => accumulator.FlushCheckpointWakeSequenceForTest == firstCheckpoint, s_bound);

            await cts.CancelAsync();
            await Assert.That(async () => await canceledFlush.WaitAsync(s_bound)).Throws<OperationCanceledException>();
            await Assert.That(accumulator.FlushCheckpointWakeSequenceForTest).IsEqualTo(long.MaxValue)
                .Because("the canceled flush retires its registration");

            // A newer batch enters the pipeline while the first flush's batch is still in
            // flight, so a later flush waits at a higher checkpoint and can now register it.
            firstBatch = await DrainAsync(accumulator, new TopicPartition(Topic, 0));
            await Assert.That(await AccumulatorTestHelpers.AppendNullRecordAsync(
                accumulator, Topic, partition: 1, partitionCount: 2)).IsTrue();
            await AccumulatorTestHelpers.SealAllAsync(accumulator);
            secondBatch = await DrainAsync(accumulator, new TopicPartition(Topic, 1));
            long laterCheckpoint = accumulator.CaptureFlushCheckpointForTest();
            await Assert.That(laterCheckpoint).IsGreaterThan(firstCheckpoint);

            Task laterFlush = accumulator.FlushAsync(CancellationToken.None).AsTask();
            await TestWait.UntilAsync(() => accumulator.FlushCheckpointWakeSequenceForTest == laterCheckpoint, s_bound);

            CompleteAndReturn(accumulator, firstBatch, baseOffset: 0);
            firstBatch = null;
            await Assert.That(laterFlush.IsCompleted).IsFalse();

            CompleteAndReturn(accumulator, secondBatch, baseOffset: 1);
            secondBatch = null;
            await laterFlush.WaitAsync(s_bound);
        }
        finally
        {
            accumulator.AfterFlushCheckpointCapturedForTest = null;
            if (firstBatch is not null)
            {
                CompleteAndReturn(accumulator, firstBatch, baseOffset: 0);
            }

            if (secondBatch is not null)
            {
                CompleteAndReturn(accumulator, secondBatch, baseOffset: 1);
            }

            await accumulator.DisposeAsync();
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task FlushAsync_WaitingOnBlockedAppendWorker_CompletesWhenDisposed()
    {
        // A flush waiting for an append worker stops waiting when the accumulator is disposed,
        // even while the worker stays blocked; disposal fails what the worker still holds.
        const string Topic = "flush-checkpoint-handoff-dispose";
        var accumulator = new RecordAccumulator(CreateOptions());
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);
        using var workerCts = new CancellationTokenSource();
        accumulator.StartAppendWorkers(workerCts.Token);
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        using var releaseWorker = new ManualResetEventSlim(false);
        var workerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accumulator.BeforeAppendWorkerAppendForTest = () =>
        {
            workerEntered.TrySetResult();
            // Blocks longer than Bound so the flush cannot finish by outwaiting the worker.
            releaseWorker.Wait(s_bound * 3);
        };
        Task? disposeTask = null;

        try
        {
            PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
            EnqueueNullRecord(accumulator, Topic, partition: 0, completion);
            await workerEntered.Task.WaitAsync(s_bound);

            Task flushTask = accumulator.FlushAsync(CancellationToken.None).AsTask();
            await Assert.That(flushTask.IsCompleted).IsFalse();

            // DisposeAsync itself waits (bounded) for the blocked worker, so it is not awaited
            // until the worker is released below.
            disposeTask = accumulator.DisposeAsync().AsTask();

            await flushTask.WaitAsync(s_bound);
        }
        finally
        {
            releaseWorker.Set();
            accumulator.BeforeAppendWorkerAppendForTest = null;
            await (disposeTask ?? accumulator.DisposeAsync().AsTask());
            await pool.DisposeAsync();
        }
    }

    private static ProducerOptions CreateOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "flush-checkpoint-tests",
            BufferMemory = ulong.MaxValue,
            BatchSize = 100,
            LingerMs = 60_000
        };
    }

    private static void EnqueueNullRecord(
        RecordAccumulator accumulator, string topic, int partition, PooledValueTaskSource<RecordMetadata> completion)
    {
        accumulator.EnqueueAppend(
            topic,
            partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completion,
            CancellationToken.None,
            partitionCount: 2);
    }

    private static async Task<ReadyBatch> DrainAsync(RecordAccumulator accumulator, TopicPartition topicPartition)
    {
        ReadyBatch? batch = null;
        await TestWait.UntilAsync(() => accumulator.TryDrainBatch(topicPartition, out batch), s_bound);
        return batch!;
    }

    private static void CompleteAndReturn(RecordAccumulator accumulator, ReadyBatch batch, long baseOffset)
    {
        batch.CompleteSend(baseOffset, DateTimeOffset.UnixEpoch);
        accumulator.ReleaseBatchMemory(batch);
        accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReturnReadyBatch(batch);
    }
}
