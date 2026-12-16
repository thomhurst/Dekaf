using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class PartitionedConsumerRuntimeTests
{
    [Test]
    public async Task CommitObserver_PeriodicCommit_ObservesBeforeAndAfterRequest()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(20),
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        ObservedCommitStart started = observer.Started.First();
        await Assert.That(started.Reason).IsEqualTo(OffsetCommitReason.Periodic);
        await Assert.That(started.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) });
        // The start callback ran before the consumer received the request.
        await Assert.That(started.AttemptsAtStart).IsEqualTo(0);
        await Assert.That(completed.Reason).IsEqualTo(OffsetCommitReason.Periodic);
        await Assert.That(completed.State).IsSameReferenceAs(started.State);
        await Assert.That(completed.Exception).IsNull();
    }

    [Test]
    public async Task CommitObserver_FailedCommit_ReportsException()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var failure = new GroupException(ErrorCode.GroupAuthorizationFailed, "denied");
        consumer.CommitFailures.Enqueue(failure);
        var observer = new RecordingCommitObserver(consumer);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(20),
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));

        await Assert.ThrowsAsync<GroupException>(async () => await runTask.WaitAsync(cts.Token).ConfigureAwait(false));
        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Assert.That(completed.Exception).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task CommitObserver_RevokeCommit_ReportsRevokeReason()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        TaskCompletionSource processed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, _, _) =>
            {
                processed.TrySetResult();
                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await consumer.RevokeFromCoordinatorAsync(partition).ConfigureAwait(false);

        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(completed.Reason).IsEqualTo(OffsetCommitReason.Revoke);
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) });
        await Assert.That(completed.Exception).IsNull();
    }

    [Test]
    public async Task CommitObserver_AssignmentRemovedPartition_ReportsRevokeReason()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        TaskCompletionSource processed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, _, _) =>
            {
                processed.TrySetResult();
                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        // No revoke callback: the runtime finds the removed partition when it syncs the assignment.
        consumer.SetAssignment();

        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(completed.Reason).IsEqualTo(OffsetCommitReason.Revoke);
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) });
    }

    [Test]
    public async Task CommitObserver_ShutdownCommit_ReportsStopReason()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        TaskCompletionSource processed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, _, _) =>
            {
                processed.TrySetResult();
                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(completed.Reason).IsEqualTo(OffsetCommitReason.Stop);
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) });
    }

    [Test]
    public async Task CommitObserver_SeekCommit_ReportsSeekReason()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true };
        consumer.SetAssignment(partition);
        consumer.Enqueue(Enumerable.Range(0, 5).Select(offset => CreateResult(partition, offset)).ToArray());
        var observer = new RecordingCommitObserver(consumer);

        var control = new PartitionedProcessingControl();
        TaskCompletionSource firstPass = NewCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                if (message.Offset == 4)
                {
                    firstPass.TrySetResult();
                }

                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions
            {
                Control = control,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                CommitObserver = observer
            },
            cts.Token).AsTask();

        await firstPass.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await control.SeekAsync(new TopicPartitionOffset(partition.Topic, partition.Partition, 2), cts.Token)
            .ConfigureAwait(false);
        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(completed.Reason).IsEqualTo(OffsetCommitReason.Seek);
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 2) });
        // The seek target is not the completed frontier, so no record count is tracked for it.
        await Assert.That(completed.CompletedRecordCount).IsEqualTo(0L);
    }

    [Test]
    public async Task CommitObserver_PartitionOrderedRecords_CountsRecordsNotOffsets()
    {
        RecordingCommitObserver observer = await RunUntilStopCommitAsync(
            (consumer, options, lastSeen, token) => consumer.RunPartitionedAsync(
                (_, message, _) => SignalLast(lastSeen, message), options, token)).ConfigureAwait(false);

        await AssertGappedStopCommitAsync(observer).ConfigureAwait(false);
    }

    [Test]
    public async Task CommitObserver_PartitionOrderedBatches_CountsRecordsNotOffsets()
    {
        RecordingCommitObserver observer = await RunUntilStopCommitAsync(
            (consumer, options, lastSeen, token) => consumer.RunPartitionedBatchesAsync(
                (_, messages, _) => SignalLast(lastSeen, messages[messages.Count - 1]),
                options,
                token),
            maxHandlerBatchSize: 2).ConfigureAwait(false);

        await AssertGappedStopCommitAsync(observer).ConfigureAwait(false);
    }

    [Test]
    public async Task CommitObserver_KeyOrderedRecords_CountsRecordsNotOffsets()
    {
        RecordingCommitObserver observer = await RunUntilStopCommitAsync(
            (consumer, options, lastSeen, token) => consumer.RunPartitionedAsync(
                (_, message, _) => SignalLast(lastSeen, message),
                options,
                token),
            PartitionedProcessingOrder.Key,
            maxConcurrentHandlers: 2).ConfigureAwait(false);

        await AssertGappedStopCommitAsync(observer).ConfigureAwait(false);
    }

    [Test]
    public async Task CommitObserver_ManualOutOfOrderCompletion_CountsRecordsNotOffsets()
    {
        RecordingCommitObserver observer = await RunUntilStopCommitAsync(
            (consumer, options, lastSeen, token) => consumer.RunPartitionedAsync(
                async (context, cancellationToken) =>
                {
                    var received = new List<ConsumeResult<string, string>>();
                    await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                    {
                        received.Add(message);
                        if (received.Count < s_gappedOffsets.Length)
                        {
                            continue;
                        }

                        // Complete the last record first, then the first, so ranges merge in the tree.
                        context.MarkProcessed(received[2]);
                        context.MarkProcessed(received[0]);
                        context.MarkProcessed(received[1]);
                        lastSeen.TrySetResult();
                    }
                },
                options,
                token)).ConfigureAwait(false);

        await AssertGappedStopCommitAsync(observer).ConfigureAwait(false);
    }

    [Test]
    public async Task CommitObserver_PeriodicCommits_CountOnlyRecordsSincePreviousCommit()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(20),
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(s_gappedOffsets.Select(offset => CreateResult(partition, offset)).ToArray());
        await Assert.That(() => observer.Completions.Any(static c => c.Offsets[0].Offset == 10))
            .Eventually(found => found.IsTrue(), TimeSpan.FromSeconds(5));

        consumer.Enqueue(CreateResult(partition, 20), CreateResult(partition, 25));
        await Assert.That(() => observer.Completions.Any(static c => c.Offsets[0].Offset == 26))
            .Eventually(found => found.IsTrue(), TimeSpan.FromSeconds(5));
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        ObservedCommitCompletion[] completions = observer.Completions.ToArray();
        int firstIndex = Array.FindIndex(completions, static c => c.Offsets[0].Offset == 10);
        await Assert.That(completions.Take(firstIndex + 1).Sum(static c => c.CompletedRecordCount)).IsEqualTo(3L);
        await Assert.That(completions.Skip(firstIndex + 1).Sum(static c => c.CompletedRecordCount)).IsEqualTo(2L);
    }

    [Test]
    public async Task CommitObserver_IgnoreRestart_CountsRecordsTheFailedLaneCompleted()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        int attempts = 0;
        TaskCompletionSource restarted = NewCompletionSource();
        TaskCompletionSource lastSeen = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                bool failing = Interlocked.Increment(ref attempts) == 1;
                if (!failing)
                {
                    restarted.TrySetResult();
                }

                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    if (failing && message.Offset == 1)
                    {
                        throw new InvalidOperationException("ignored failure");
                    }

                    context.MarkProcessed(message);
                    if (message.Offset == 2)
                    {
                        lastSeen.TrySetResult();
                    }
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                IgnoreRestartBackoff = TimeSpan.FromMilliseconds(1),
                IgnoreRestartBackoffMax = TimeSpan.FromMilliseconds(1),
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                CommitObserver = observer
            },
            cts.Token).AsTask();

        // Record 0 completes on the failing lane without a commit; record 1 fails it.
        consumer.Enqueue(CreateResult(partition, 0), CreateResult(partition, 1));
        await restarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        consumer.Enqueue(CreateResult(partition, 2));
        await lastSeen.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 3) });
        // Records 0 and 2 completed; the skipped record 1 did not.
        await Assert.That(completed.CompletedRecordCount).IsEqualTo(2L);
    }

    [Test]
    public async Task CommitObserver_IgnoreRestart_CountsCompletionsAboveTheFailedLaneFrontier()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        int attempts = 0;
        TaskCompletionSource restarted = NewCompletionSource();
        TaskCompletionSource lastSeen = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                bool failing = Interlocked.Increment(ref attempts) == 1;
                if (!failing)
                {
                    restarted.TrySetResult();
                }

                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    if (failing)
                    {
                        // Record 0 stays unfinished below the completed record 1.
                        if (message.Offset == 1)
                        {
                            context.MarkProcessed(message);
                            throw new InvalidOperationException("ignored failure");
                        }

                        continue;
                    }

                    context.MarkProcessed(message);
                    if (message.Offset == 2)
                    {
                        lastSeen.TrySetResult();
                    }
                }
            },
            IgnoreRestartOptions(observer),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0), CreateResult(partition, 1));
        await restarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        consumer.Enqueue(CreateResult(partition, 2));
        await lastSeen.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 3) });
        // Records 1 and 2 completed; the unfinished record 0 did not.
        await Assert.That(completed.CompletedRecordCount).IsEqualTo(2L);
    }

    [Test]
    public async Task CommitObserver_KeyOrderedIgnoreRestart_CountsCompletionsAboveTheFailedLaneFrontier()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        TaskCompletionSource secondCompleted = NewCompletionSource();
        TaskCompletionSource lastSeen = NewCompletionSource();
        int failed = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (_, message, cancellationToken) =>
            {
                switch (message.Offset)
                {
                    case 0 when Interlocked.Exchange(ref failed, 1) == 0:
                        // Record 1 has a different key, so it completes above the unfinished head.
                        await secondCompleted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        throw new InvalidOperationException("ignored failure");
                    case 1:
                        secondCompleted.TrySetResult();
                        break;
                    case 2:
                        lastSeen.TrySetResult();
                        break;
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                IgnoreRestartBackoff = TimeSpan.FromMilliseconds(1),
                IgnoreRestartBackoffMax = TimeSpan.FromMilliseconds(1),
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                CommitObserver = observer,
                Ordering = PartitionedProcessingOrder.Key,
                MaxConcurrentHandlersPerPartition = 2
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0, key: "key-0"), CreateResult(partition, 1, key: "key-1"));
        // The runtime resumes the partition as it restarts the lane; a record routed earlier would be skipped.
        await Assert.That(() => consumer.ResumeCalls.Any(calls => calls.Contains(partition)))
            .Eventually(resumed => resumed.IsTrue(), TimeSpan.FromSeconds(5));
        consumer.Enqueue(CreateResult(partition, 2, key: "key-2"));
        await lastSeen.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 3) });
        // Records 1 and 2 completed; the failed record 0 did not.
        await Assert.That(completed.CompletedRecordCount).IsEqualTo(2L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task KeyOrderedIgnore_ReplaysOnlyUndispatchedRecords(bool failAgain)
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        var seen = new ConcurrentQueue<long>();
        TaskCompletionSource otherKey = NewCompletionSource();
        TaskCompletionSource replayed = NewCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = consumer.RunPartitionedAsync(
            async (_, message, token) =>
            {
                seen.Enqueue(message.Offset);
                switch (message.Offset)
                {
                    case 0:
                        await otherKey.Task.WaitAsync(token);
                        throw new InvalidOperationException("ignored failure");
                    case 1 when failAgain:
                        throw new InvalidOperationException("second ignored failure");
                    case 5:
                        replayed.TrySetResult();
                        break;
                    case 8:
                        otherKey.TrySetResult();
                        break;
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                IgnoreRestartBackoff = TimeSpan.FromMilliseconds(1),
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                CommitObserver = observer,
                Ordering = PartitionedProcessingOrder.Key,
                MaxConcurrentHandlersPerPartition = 2,
                MaxBufferedRecordsPerPartition = 8
            }, cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0, key: "a"), CreateResult(partition, 1, key: "a"),
            CreateResult(partition, 3, key: "b"), CreateResult(partition, 5, key: "a"),
            CreateResult(partition, 8, key: "b"));
        await replayed.Task.WaitAsync(cts.Token);
        await StopRuntimeAsync(cts, run);
        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(seen.ToArray()).IsEquivalentTo(new long[] { 0, 3, 8, 1, 5 });
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 9) });
        await Assert.That(completed.CompletedRecordCount).IsEqualTo(failAgain ? 3L : 4L);
    }

    [Test]
    public async Task KeyOrderedIgnore_FailedBatchThenReplayFailure_CountsOnlySuccessfulRecords()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        var seen = new ConcurrentQueue<(long Offset, int BatchIndex)>();
        TaskCompletionSource otherKey = NewCompletionSource();
        TaskCompletionSource replayed = NewCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task run = consumer.RunPartitionedBatchesAsync(
            async (_, messages, token) =>
            {
                for (int i = 0; i < messages.Count; i++)
                {
                    seen.Enqueue((messages[i].Offset, i));
                }

                switch (messages[0].Offset)
                {
                    case 0:
                        // Hold key a until all its followers are queued, forcing [1, 2] into one batch.
                        await otherKey.Task.WaitAsync(token);
                        break;
                    case 1:
                        throw new InvalidOperationException("ignored batch failure");
                    case 3:
                        throw new InvalidOperationException("ignored replay failure");
                    case 5:
                        replayed.TrySetResult();
                        break;
                    case 8:
                        otherKey.TrySetResult();
                        break;
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                IgnoreRestartBackoff = TimeSpan.FromMilliseconds(1),
                IgnoreRestartBackoffMax = TimeSpan.FromMilliseconds(1),
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                CommitObserver = observer,
                Ordering = PartitionedProcessingOrder.Key,
                MaxConcurrentHandlersPerPartition = 2,
                MaxBufferedRecordsPerPartition = 8,
                MaxHandlerBatchSize = 2
            }, cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0, key: "a"), CreateResult(partition, 1, key: "a"),
            CreateResult(partition, 2, key: "a"), CreateResult(partition, 3, key: "a"),
            CreateResult(partition, 5, key: "a"), CreateResult(partition, 8, key: "b"));
        await replayed.Task.WaitAsync(cts.Token);
        await StopRuntimeAsync(cts, run);

        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(seen.ToArray()).IsEquivalentTo(new (long, int)[] { (0, 0), (8, 0), (1, 0), (2, 1), (3, 0), (5, 0) });
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 9) });
        // Only 0, 8 and 5 completed successfully.
        await Assert.That(completed.CompletedRecordCount).IsEqualTo(3L);
    }

    private static PartitionedProcessingOptions IgnoreRestartOptions(RecordingCommitObserver observer)
    {
        return new()
        {
            ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
            IgnoreRestartBackoff = TimeSpan.FromMilliseconds(1),
            IgnoreRestartBackoffMax = TimeSpan.FromMilliseconds(1),
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
            CommitObserver = observer
        };
    }

    // Compacted offsets: three records spanning offsets 0 to 9.
    private static readonly long[] s_gappedOffsets = [0, 4, 9];

    private static ValueTask SignalLast(TaskCompletionSource lastSeen, ConsumeResult<string, string> message)
    {
        if (message.Offset == s_gappedOffsets[^1])
        {
            lastSeen.TrySetResult();
        }

        return ValueTask.CompletedTask;
    }

    // Stops after the last record reaches its handler; the default drain stop lets it finish
    // before the stop commit, so that commit covers all three records.
    private static async Task<RecordingCommitObserver> RunUntilStopCommitAsync(
        Func<TestConsumer, PartitionedProcessingOptions, TaskCompletionSource, CancellationToken, ValueTask> run,
        PartitionedProcessingOrder ordering = PartitionedProcessingOrder.Partition,
        int maxConcurrentHandlers = 1,
        int maxHandlerBatchSize = 1)
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        var options = new PartitionedProcessingOptions
        {
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
            CommitObserver = observer,
            Ordering = ordering,
            MaxConcurrentHandlersPerPartition = maxConcurrentHandlers,
            MaxHandlerBatchSize = maxHandlerBatchSize
        };

        TaskCompletionSource lastSeen = NewCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = run(consumer, options, lastSeen, cts.Token).AsTask();
        consumer.Enqueue(s_gappedOffsets.Select(offset => CreateResult(partition, offset, key: $"key-{offset}")).ToArray());
        await lastSeen.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
        await observer.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        return observer;
    }

    private static async Task AssertGappedStopCommitAsync(RecordingCommitObserver observer)
    {
        ObservedCommitStart started = observer.Started.Single();
        ObservedCommitCompletion completed = await observer.Completed.Task.ConfigureAwait(false);
        await Assert.That(completed.Reason).IsEqualTo(OffsetCommitReason.Stop);
        await Assert.That(completed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 10) });
        await Assert.That(started.CompletedRecordCount).IsEqualTo(3L);
        await Assert.That(completed.CompletedRecordCount).IsEqualTo(3L);
    }

    [Test]
    public async Task CommitObserver_ThrowingObserver_DoesNotChangeCommit()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new ThrowingCommitObserver();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(20),
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await Assert.That(() => consumer.CommitCalls.SelectMany(static offsets => offsets).ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) }), TimeSpan.FromSeconds(5));
        await Assert.That(() => Volatile.Read(ref observer.CompletedCalls)).Eventually(calls => calls.IsEqualTo(1), TimeSpan.FromSeconds(5));
        await Assert.That(runTask.IsCompleted).IsFalse();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task CommitObserver_HandlerRequestedCommit_IsNotObserved()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new RecordingCommitObserver(consumer);
        TaskCompletionSource committed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    await context.CommitProcessedAsync(cancellationToken).ConfigureAwait(false);
                    committed.TrySetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.UserManaged,
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await committed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(consumer.CommitAttempts).IsEqualTo(1);
        await Assert.That(observer.Started).IsEmpty();
    }

    [Test]
    public async Task CommitObserver_CannotChangeCommittedOffsets()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var observer = new MutatingCommitObserver();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(20),
                CommitObserver = observer
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await observer.Completed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(observer.WriteFailure).IsTypeOf<NotSupportedException>();
        await Assert.That(consumer.CommitCalls.First()).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) });
    }

    private sealed record ObservedCommitStart(
        OffsetCommitReason Reason,
        TopicPartitionOffset[] Offsets,
        object State,
        int AttemptsAtStart,
        long CompletedRecordCount);

    private sealed record ObservedCommitCompletion(
        OffsetCommitReason Reason,
        TopicPartitionOffset[] Offsets,
        object? State,
        Exception? Exception,
        long CompletedRecordCount);

    private sealed class RecordingCommitObserver(TestConsumer consumer) : IOffsetCommitObserver
    {
        public ConcurrentQueue<ObservedCommitStart> Started
        {
            get;
        } = new();

        public TaskCompletionSource<ObservedCommitCompletion> Completed
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public object? OnCommitStarting(OffsetCommitObservation observation)
        {
            object state = new object();
            Started.Enqueue(new ObservedCommitStart(
                observation.Reason,
                observation.Offsets.ToArray(),
                state,
                consumer.CommitAttempts,
                observation.CompletedRecordCount));
            return state;
        }

        public ConcurrentQueue<ObservedCommitCompletion> Completions
        {
            get;
        } = new();

        public void OnCommitCompleted(OffsetCommitObservation observation, object? state, Exception? exception)
        {
            var completion = new ObservedCommitCompletion(
                observation.Reason,
                observation.Offsets.ToArray(),
                state,
                exception,
                observation.CompletedRecordCount);
            Completions.Enqueue(completion);
            Completed.TrySetResult(completion);
        }
    }

    private sealed class MutatingCommitObserver : IOffsetCommitObserver
    {
        public Exception? WriteFailure;

        public TaskCompletionSource Completed
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public object? OnCommitStarting(OffsetCommitObservation observation)
        {
            try
            {
                ((IList<TopicPartitionOffset>)observation.Offsets)[0] = new TopicPartitionOffset("topic-a", 0, 999);
            }
            catch (Exception exception)
            {
                WriteFailure = exception;
            }

            return null;
        }

        public void OnCommitCompleted(OffsetCommitObservation observation, object? state, Exception? exception)
        {
            Completed.TrySetResult();
        }
    }

    private sealed class ThrowingCommitObserver : IOffsetCommitObserver
    {
        public int CompletedCalls;

        public object? OnCommitStarting(OffsetCommitObservation observation)
        {
            throw new InvalidOperationException("start");
        }

        public void OnCommitCompleted(OffsetCommitObservation observation, object? state, Exception? exception)
        {
            Interlocked.Increment(ref CompletedCalls);
            throw new InvalidOperationException("complete");
        }
    }
}
