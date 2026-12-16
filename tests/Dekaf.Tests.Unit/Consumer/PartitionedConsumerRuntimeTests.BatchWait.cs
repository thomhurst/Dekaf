using System.Diagnostics;
using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class PartitionedConsumerRuntimeTests
{
    [Test]
    [Arguments(-1L)]
    [Arguments(2147483648L)]
    public async Task BatchWait_RejectsInvalidDuration(long milliseconds)
    {
        var options = new PartitionedProcessingOptions { MaxHandlerBatchWait = TimeSpan.FromMilliseconds(milliseconds) };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await new TestConsumer().RunPartitionedBatchesAsync(static (_, _, _) => default, options));
    }

    [Test]
    [Arguments(PartitionedProcessingOrder.Key)]
    [Arguments(PartitionedProcessingOrder.Partition)]
    public async Task BatchWait_FullBatchBypassesWaitAndDrainFlushesTail(PartitionedProcessingOrder order)
    {
        var partition = new TopicPartition("test", 0);
        var batches = new List<long[]>();
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition);
        lane.TryEnqueueForTest(CreateResult(partition, 0, key: "a"));
        lane.TryEnqueueForTest(CreateResult(partition, 1, key: "b"));
        lane.TryEnqueueForTest(CreateResult(partition, 2, key: "b"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = RunTimedBatches(lane, order, TimeSpan.FromMinutes(1), batches, timeout.Token);

        await Assert.That(batches.Count).IsEqualTo(1);
        await Assert.That(batches[0]).IsEquivalentTo(order == PartitionedProcessingOrder.Key ? new long[] { 1, 2 } : [0, 1]);
        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        await run.WaitAsync(timeout.Token);
        await Assert.That(batches.Count).IsEqualTo(2);
        await Assert.That(batches[1].Single()).IsEqualTo(order == PartitionedProcessingOrder.Key ? 0L : 2L);
        await Assert.That(lane.GetCommitOffset()!.Value.Offset).IsEqualTo(3L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BatchWait_PartialBatchExpiresOrIsDiscardedOnSeek(bool seek)
    {
        var partition = new TopicPartition("test", 0);
        var batches = new List<long[]>();
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition);
        lane.TryEnqueueForTest(CreateResult(partition, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        TimeSpan wait = seek ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(100);
        long start = Stopwatch.GetTimestamp();
        TimeSpan elapsed = default;
        Task run = RunTimedBatches(lane, PartitionedProcessingOrder.Key, wait, batches, timeout.Token,
            onBatch: () => elapsed = Stopwatch.GetElapsedTime(start));
        if (seek)
        {
            lane.DiscardQueuedRecords();
        }
        else
        {
            await Assert.That(() => lane.GetCommitOffset()?.Offset).Eventually(offset => offset.IsEqualTo(1L), TimeSpan.FromSeconds(5));
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        await run.WaitAsync(timeout.Token);
        await Assert.That(batches.Count).IsEqualTo(seek ? 0 : 1);
        if (!seek)
        {
            await Assert.That(elapsed).IsGreaterThanOrEqualTo(wait);
        }
    }

    [Test]
    public async Task BatchWait_DrainAtCapacityWakesPartialBatches()
    {
        var partition = new TopicPartition("test", 0);
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition);
        lane.TryEnqueueForTest(CreateResult(partition, 0, key: "a"));
        lane.TryEnqueueForTest(CreateResult(partition, 1, key: "b"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var batches = new List<long[]>();
        Task run = RunTimedBatches(lane, PartitionedProcessingOrder.Key, TimeSpan.FromMinutes(1),
            batches, timeout.Token, capacity: 2);

        await Assert.That(lane.HasQueuedMessage).IsFalse();
        await Assert.That(batches.Count).IsEqualTo(0);
        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        await run.WaitAsync(timeout.Token);

        await Assert.That(batches.Count).IsEqualTo(2);
        await Assert.That(lane.GetCommitOffset()!.Value.Offset).IsEqualTo(2L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BatchWait_FlushDoesNotInvokeHandlersInline(bool transactionBarrier)
    {
        var partition = new TopicPartition("test", 0);
        using var gate = new TransactionReadGate();
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition, transactionBarrier ? gate : null);
        lane.TryEnqueueForTest(CreateResult(partition, 0, key: "a"));
        lane.TryEnqueueForTest(CreateResult(partition, 1, key: "b"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var batches = new List<long[]>();
        Thread? caller = Thread.CurrentThread;
        bool ranInline = false;
        Task run = RunTimedBatches(lane, PartitionedProcessingOrder.Key, TimeSpan.FromMinutes(1),
            batches, timeout.Token, capacity: 2, onBatch: () => ranInline |= Thread.CurrentThread == caller);

        // At capacity there is no pending channel read to race the explicit wake.
        if (transactionBarrier)
        {
            gate.Close();
            lane.WakeDispatcher();
        }
        else
        {
            await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        }

        caller = null;
        if (transactionBarrier)
        {
            await Assert.That(() => lane.HasUncompletedReads).Eventually(value => value.IsFalse(), TimeSpan.FromSeconds(5));
            gate.Open();
            await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        }

        await run.WaitAsync(timeout.Token);
        await Assert.That(batches.Count).IsEqualTo(2);
        await Assert.That(ranInline).IsFalse();
    }

    [Test]
    public async Task BatchWait_ExpiryAtCapacityResumesInput()
    {
        var partition = new TopicPartition("test", 0);
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition);
        lane.TryEnqueueForTest(CreateResult(partition, 0, key: "a"));
        lane.TryEnqueueForTest(CreateResult(partition, 1, key: "b"));
        lane.TryEnqueueForTest(CreateResult(partition, 2, key: "c"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var batches = new List<long[]>();
        Task run = RunTimedBatches(lane, PartitionedProcessingOrder.Key, TimeSpan.FromMilliseconds(50),
            batches, timeout.Token, capacity: 2);
        try
        {
            await Assert.That(() => lane.GetCommitOffset()?.Offset).Eventually(offset => offset.IsEqualTo(3L), TimeSpan.FromSeconds(5));
        }
        finally
        {
            await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
            await run.WaitAsync(timeout.Token);
        }

        await Assert.That(batches.Count).IsEqualTo(3);
    }

    [Test]
    public async Task BatchWait_BusyKeyRunsFullBatchesBeforeWaitingForTail()
    {
        var partition = new TopicPartition("test", 0);
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition);
        for (int i = 0; i < 5; i++)
        {
            lane.TryEnqueueForTest(CreateResult(partition, i, key: "a"));
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sizes = new List<int>();
        PartitionProcessor<string, string> processor = PartitionedConsumerExtensions.CreateBatchProcessor<string, string>((_, records, token) =>
        {
            sizes.Add(records.Count);
            return sizes.Count == 1 ? new ValueTask(release.Task.WaitAsync(token)) : default;
        }, new PartitionedProcessingOptions
        {
            Ordering = PartitionedProcessingOrder.Key,
            MaxHandlerBatchSize = 2,
            MaxHandlerBatchWait = TimeSpan.FromMinutes(1)
        }, null);
        Task run = processor(new PartitionProcessorContext<string, string>(lane), timeout.Token).AsTask();
        await Assert.That(lane.HasQueuedMessage).IsFalse();
        release.SetResult();
        await Assert.That(() => lane.GetCommitOffset()?.Offset).Eventually(offset => offset.IsEqualTo(4L), TimeSpan.FromSeconds(5));
        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        await run.WaitAsync(timeout.Token);
        await Assert.That(sizes).IsEquivalentTo([2, 2, 1]);
    }

    [Test]
    [Arguments(PartitionedProcessingOrder.Key, false)]
    [Arguments(PartitionedProcessingOrder.Partition, false)]
    [Arguments(PartitionedProcessingOrder.Key, true)]
    public async Task BatchWait_TransactionalSeek_OnlyDiscardsUndispatchedSuffix(PartitionedProcessingOrder order, bool completeLaterKey)
    {
        var partition = new TopicPartition("test", 0);
        using var gate = new TransactionReadGate();
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition, gate);
        lane.TryEnqueueForTest(CreateResult(partition, 0, key: "a"));
        if (completeLaterKey)
        {
            lane.TryEnqueueForTest(CreateResult(partition, 1, key: "b"));
            lane.TryEnqueueForTest(CreateResult(partition, 2, key: "b"));
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var batches = new List<long[]>();
        Task run = RunTimedBatches(lane, order, TimeSpan.FromMinutes(1), batches, timeout.Token);
        await Assert.That(lane.HasUncompletedReads).IsTrue();
        lane.DiscardQueuedRecords();
        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        await run.WaitAsync(timeout.Token);

        await Assert.That(batches.Count).IsEqualTo(completeLaterKey ? 1 : 0);
        await Assert.That(lane.GetCommitOffset()).IsNull();
        await Assert.That(lane.HasUncompletedReads).IsEqualTo(completeLaterKey);
    }

    [Test]
    public async Task BatchWait_IgnoreRewindsBeforeQueuedRecordsAfterHandlerFailure()
    {
        var partition = new TopicPartition("test", 0);
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition);
        for (int i = 0; i < 6; i++)
        {
            lane.TryEnqueueForTest(CreateResult(partition, i));
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        TaskCompletionSource failure = NewCompletionSource();
        PartitionProcessor<string, string> processor = PartitionedConsumerExtensions.CreateBatchProcessor<string, string>(
            (_, _, token) => new ValueTask(failure.Task.WaitAsync(token)),
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                MaxHandlerBatchSize = 2,
                MaxHandlerBatchWait = TimeSpan.FromMinutes(1)
            }, null);
        Task run = processor(new PartitionProcessorContext<string, string>(lane), timeout.Token).AsTask();
        await Assert.That(lane.HasQueuedMessage).IsFalse();
        failure.SetException(new InvalidOperationException("handler failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await run);
        await Assert.That(lane.FirstUndeliveredOffset?.Offset).IsEqualTo(2L);
    }

    [Test]
    public async Task BatchWait_IgnoreReplaysSparseKeyOnce()
    {
        var partition = new TopicPartition("test", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        consumer.Enqueue(CreateResult(partition, 0, key: "A"), CreateResult(partition, 1, key: "B"),
            CreateResult(partition, 2, key: "B"), CreateResult(partition, 3, key: "A"));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var seen = new List<long>();
        TaskCompletionSource finished = NewCompletionSource();
        Task run = consumer.RunPartitionedBatchesAsync((_, batch, _) =>
        {
            seen.AddRange(batch.Select(record => record.Offset));
            if (batch[0].Offset == 1 && seen.Count == 2)
            {
                throw new InvalidOperationException("ignored failure");
            }

            finished.TrySetResult();
            return default;
        }, new PartitionedProcessingOptions
        {
            Ordering = PartitionedProcessingOrder.Key,
            MaxConcurrentHandlersPerPartition = 1,
            MaxHandlerBatchSize = 2,
            MaxHandlerBatchWait = TimeSpan.FromMinutes(1),
            ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
        }, timeout.Token).AsTask();

        try
        {
            await Assert.That(() => consumer.ResumeCalls.Any(calls => calls.Contains(partition)))
                .Eventually(resumed => resumed.IsTrue(), TimeSpan.FromSeconds(5));
            await Assert.That(consumer.SeekCalls.Single().Offset).IsEqualTo(0L);
            await finished.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            await StopRuntimeAsync(timeout, run);
        }

        await Assert.That(seen.ToArray()).IsEquivalentTo(new long[] { 1, 2, 0, 3 });
    }

    [Test]
    public async Task BatchWait_CancelDoesNotFlushPartialBatch()
    {
        var partition = new TopicPartition("test", 0);
        PartitionLane<string, string> lane = CreateBatchWaitLane(partition);
        lane.TryEnqueueForTest(CreateResult(partition, 0));
        int calls = 0;
        lane.Start(PartitionedConsumerExtensions.CreateBatchProcessor<string, string>((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return default;
        }, new PartitionedProcessingOptions
        {
            MaxHandlerBatchSize = 2,
            MaxHandlerBatchWait = TimeSpan.FromMinutes(1)
        }, null));

        await Assert.That(() => lane.HasQueuedMessage).Eventually(value => value.IsFalse(), TimeSpan.FromSeconds(5));
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Cancel, TimeSpan.FromSeconds(5))).IsNull();
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(5))).IsNull();
        await Assert.That(lane.IsCancelling).IsTrue();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task BatchWait_TransactionBarrierFlushesPartialBatch()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = consumer.RunPartitionedBatchesAsync((_, batch, _) =>
        {
            transactions.Produce(batch[0].Offset);
            return default;
        }, new PartitionedProcessingOptions
        {
            MaxHandlerBatchSize = 2,
            MaxHandlerBatchWait = TimeSpan.FromMinutes(1),
            CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
            TransactionalProducer = transactions.Producer,
            CommitInterval = TimeSpan.FromMilliseconds(20)
        }, stop.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        try
        {
            await transactions.WaitForCommitAsync(offset: 1, stop.Token);
            transactions.AssertOutputMatchesOffsets(partition);
        }
        finally
        {
            await StopRuntimeAsync(stop, run);
        }
    }

    private static PartitionLane<string, string> CreateBatchWaitLane(TopicPartition partition, TransactionReadGate? gate = null)
    {
        return new PartitionLane<string, string>(partition, 32, static (_, _) => default,
            static _ =>
            {
            }, static (_, error) => throw error, readGate: gate);
    }

    private static Task RunTimedBatches(PartitionLane<string, string> lane, PartitionedProcessingOrder order,
        TimeSpan wait, List<long[]> batches, CancellationToken token, int capacity = 32, Action? onBatch = null)
    {
        PartitionProcessor<string, string> processor = PartitionedConsumerExtensions.CreateBatchProcessor<string, string>((_, records, _) =>
        {
            onBatch?.Invoke();
            batches.Add(records.Select(static record => record.Offset).ToArray());
            return default;
        }, new PartitionedProcessingOptions
        {
            Ordering = order,
            MaxConcurrentHandlersPerPartition = 1,
            MaxBufferedRecordsPerPartition = capacity,
            MaxHandlerBatchSize = 2,
            MaxHandlerBatchWait = wait
        }, null);
        return processor(new PartitionProcessorContext<string, string>(lane), token).AsTask();
    }
}
