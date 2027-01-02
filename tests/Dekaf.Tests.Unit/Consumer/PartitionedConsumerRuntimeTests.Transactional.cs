using Dekaf.Consumer;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class PartitionedConsumerRuntimeTests
{
    [Test]
    public async Task Transactional_PeriodicCommit_SendsCompletedOffsetsToTransaction()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();
        var observer = new RecordingCommitObserver(consumer);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                return ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions, observer: observer),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0), CreateResult(partition, 1));
        FakeTransactions.FakeTransaction committed = await transactions.WaitForCommitAsync(offset: 2, cts.Token).ConfigureAwait(false);
        ObservedCommitCompletion completed = await observer.Completed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(committed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 2) });
        await Assert.That(committed.Metadata!.GroupId).IsEqualTo("group-a");
        await Assert.That(consumer.CommitCalls).IsEmpty();
        await Assert.That(completed.Reason).IsEqualTo(OffsetCommitReason.Periodic);
        transactions.AssertOutputMatchesOffsets(partition);
    }

    [Test]
    public async Task Transactional_DrainStopDuringPeriodicCommitWait_CommitsInFlightHandlerOutput()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();
        var control = new PartitionedProcessingControl();
        TaskCompletionSource produced = NewCompletionSource();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = new CancellationTokenSource();
        Task runTask = consumer.RunPartitionedAsync(
            async (context, message, cancellationToken) =>
            {
                transactions.Produce(message.Offset);
                produced.TrySetResult();

                // Stay in flight until shutdown asks the handler to finish.
                TaskCompletionSource stopping = NewCompletionSource();
                using CancellationTokenRegistration registration = context.StopRequestedToken.Register(() => stopping.TrySetResult());
                await stopping.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            },
            TransactionalOptions(transactions, control: control),
            stop.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await produced.Task.WaitAsync(timeout.Token).ConfigureAwait(false);

        // Stop while the periodic commit waits for the in-flight handler.
        var runtime = (PartitionedConsumerRuntime<string, string>)control.Target!;
        while (!runtime.IsTransactionReadGateClosed)
        {
            await Task.Delay(1, timeout.Token).ConfigureAwait(false);
        }

        await StopRuntimeAsync(stop, runTask.WaitAsync(timeout.Token)).ConfigureAwait(false);

        await Assert.That(transactions.AbortedCount).IsEqualTo(0);
        FakeTransactions.FakeTransaction committed = await transactions.WaitForCommitAsync(offset: 1, timeout.Token).ConfigureAwait(false);
        await Assert.That(committed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) });
        transactions.AssertOutputMatchesOffsets(partition);
    }

    [Test]
    public async Task Transactional_KeyOrderedHandlers_CommitOnlyOutputOfCommittedRecords()
    {
        TopicPartition[] partitions = new[] { new TopicPartition("topic-a", 0), new TopicPartition("topic-a", 1) };
        var consumer = new TestConsumer();
        consumer.SetAssignment(partitions);
        var transactions = new FakeTransactions();
        const int RecordsPerPartition = 200;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task runTask = consumer.RunPartitionedAsync(
            async (_, message, cancellationToken) =>
            {
                // Out-of-order completion across keys, so the frontier trails completed records.
                if (message.Offset % 3 == 0)
                {
                    await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                }

                transactions.Produce(message.Partition, message.Offset);
            },
            TransactionalOptions(
                transactions,
                TimeSpan.FromMilliseconds(5),
                PartitionedProcessingOrder.Key,
                maxConcurrentHandlersPerPartition: 4),
            cts.Token).AsTask();

        // Two waves, so at least two transactions commit.
        for (int wave = 1; wave <= 2; wave++)
        {
            int end = RecordsPerPartition * wave / 2;
            for (int offset = end - (RecordsPerPartition / 2); offset < end; offset++)
            {
                foreach (TopicPartition partition in partitions)
                {
                    consumer.Enqueue(CreateResult(partition, offset, key: $"key-{offset % 7}"));
                }
            }

            foreach (TopicPartition partition in partitions)
            {
                await transactions.WaitForCommitAsync(partition, end, cts.Token).ConfigureAwait(false);
            }
        }

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(transactions.CommittedCount).IsGreaterThan(1);
        foreach (TopicPartition partition in partitions)
        {
            transactions.AssertOutputMatchesOffsets(partition);
        }
    }

    [Test]
    public async Task Transactional_FailedCommit_AbortsAndReprocessesFromCommittedOffset()
    {
        var partition = new TopicPartition("topic-a", 0);
        // Like KafkaConsumer, a batch fetched before the rewind's seek is fetched again.
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true };
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();
        transactions.CommitFailures.Enqueue(new InvalidOperationException("commit failed"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                return ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0), CreateResult(partition, 1));
        await transactions.WaitForCommitAsync(offset: 2, cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(transactions.AbortedCount).IsGreaterThanOrEqualTo(1);
        await Assert.That(consumer.SeekCalls).Contains(new TopicPartitionOffset("topic-a", 0, 0));
        transactions.AssertOutputMatchesOffsets(partition);
    }

    [Test]
    public async Task Transactional_HandlerFailure_AbortsTransactionWithoutCommit()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                return message.Offset == 1
                    ? throw new InvalidOperationException("handler failed")
                    : ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions, TimeSpan.FromMinutes(5)),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0), CreateResult(partition, 1));

        await Assert.That(async () => await runTask.WaitAsync(cts.Token).ConfigureAwait(false))
            .Throws<InvalidOperationException>();
        await Assert.That(transactions.CommittedCount).IsEqualTo(0);
        await Assert.That(transactions.AbortedCount).IsEqualTo(1);
    }

    [Test]
    public async Task Transactional_Revoke_CommitsRevokedOffsetsThroughTransaction()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();
        var outcomes = new List<PartitionedTransactionOutcome>();
        TaskCompletionSource processed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                processed.TrySetResult();
                return ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions, TimeSpan.FromMinutes(5), onTransactionCompleted: outcomes.Add),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await consumer.RevokeFromCoordinatorAsync(partition).ConfigureAwait(false);

        // The revocation callback returns only after the transaction committed.
        await Assert.That(transactions.CommittedCount).IsEqualTo(1);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        transactions.AssertOutputMatchesOffsets(partition);
        await Assert.That(consumer.CommitCalls).IsEmpty();

        // The next transaction is empty when the run stops.
        await Assert.That(outcomes).IsEquivalentTo(
            [PartitionedTransactionOutcome.Committed, PartitionedTransactionOutcome.Aborted], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Transactional_RevokedBatchHandlerThatGivesUp_AbortsMarkedRecordsToo()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();
        var parked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        PartitionedProcessingOptions options = TransactionalOptions(
            transactions,
            TimeSpan.FromMinutes(5),
            maxHandlerBatchSize: 2,
            maxHandlerBatchWait: TimeSpan.FromMinutes(1));
        Task runTask = consumer.RunPartitionedBatchesAsync(
            async (context, messages, _) =>
            {
                foreach (ConsumeResult<string, string> message in messages)
                {
                    // Output of record 1 is already in the transaction, but the record is not complete.
                    transactions.Produce(message.Offset);
                    if (message.Offset == 1)
                    {
                        parked.TrySetResult(messages.Count);
                        await Task.Delay(Timeout.Infinite, context.StopRequestedToken).ConfigureAwait(false);
                    }

                    context.MarkProcessed(message);
                }
            },
            options,
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0), CreateResult(partition, 1));
        int batchSize = await parked.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        // Record 0 is marked in the same batch that gives up record 1.
        await Assert.That(batchSize).IsEqualTo(2);
        await consumer.RevokeFromCoordinatorAsync(partition).ConfigureAwait(false);

        await transactions.WaitForAbortAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
        await Assert.That(transactions.CommittedCount).IsEqualTo(0);
    }

    [Test]
    public async Task Transactional_LostPartition_AbortsTransaction()
    {
        var lost = new TopicPartition("topic-a", 0);
        var kept = new TopicPartition("topic-a", 1);
        var consumer = new TestConsumer();
        consumer.SetAssignment(lost, kept);
        var transactions = new FakeTransactions();
        TaskCompletionSource processedLost = NewCompletionSource();
        TaskCompletionSource processedKept = NewCompletionSource();
        var outcomes = new List<PartitionedTransactionOutcome>();
        int pending = 0;
        int published = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Partition, message.Offset);
                Interlocked.Increment(ref pending);
                if (message.Partition == lost.Partition)
                {
                    processedLost.TrySetResult();
                }
                else
                {
                    processedKept.TrySetResult();
                }

                return ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions, TimeSpan.FromMinutes(5), onTransactionCompleted: outcome =>
            {
                outcomes.Add(outcome);
                int count = Interlocked.Exchange(ref pending, 0);
                if (outcome == PartitionedTransactionOutcome.Committed)
                {
                    published += count;
                }

                // Instrumentation failures must leave recovery and the final commit intact.
                throw new InvalidOperationException("observer failed");
            }),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(lost, 0));
        await processedLost.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        consumer.LoseFromCoordinator(lost);

        await transactions.WaitForAbortAsync(cts.Token).ConfigureAwait(false);
        consumer.Enqueue(CreateResult(kept, 0));
        await processedKept.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        // The lost partition's output was aborted; only the kept partition's commit is visible.
        await Assert.That(transactions.CommittedOutput(lost)).IsEmpty();
        transactions.AssertOutputMatchesOffsets(kept);
        await Assert.That(outcomes).IsEquivalentTo(
            [PartitionedTransactionOutcome.Aborted, PartitionedTransactionOutcome.Committed], CollectionOrdering.Matching);
        await Assert.That(published).IsEqualTo(1);
        await Assert.That(pending).IsEqualTo(0);
    }

    [Test]
    public async Task Transactional_BackwardSeek_CommitsSeekTargetInTransaction()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true };
        consumer.SetAssignment(partition);
        consumer.Enqueue(Enumerable.Range(0, 5).Select(offset => CreateResult(partition, offset)).ToArray());
        var transactions = new FakeTransactions();
        var control = new PartitionedProcessingControl();
        TaskCompletionSource firstPass = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                if (message.Offset == 4)
                {
                    firstPass.TrySetResult();
                }

                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions
            {
                Control = control,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
                TransactionalProducer = transactions.Producer,
                CommitInterval = TimeSpan.FromMinutes(5)
            },
            cts.Token).AsTask();

        await firstPass.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await control.SeekAsync(new TopicPartitionOffset(partition.Topic, partition.Partition, 2), cts.Token)
            .ConfigureAwait(false);

        // The seek committed the first pass's output with the seek target as the restart position.
        FakeTransactions.FakeTransaction committed = await transactions.WaitForCommitAsync(offset: 2, cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(committed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 2) });
        await Assert.That(committed.Produced.Select(output => output.Offset)).IsEquivalentTo(new long[] { 0, 1, 2, 3, 4 });
        await Assert.That(consumer.SeekCalls.Select(offset => offset.Offset)).IsEquivalentTo(new long[] { 2 });
    }

    [Test]
    public async Task Transactional_FailedSeekCommit_FailsSeekAndRewindsSeekedPartition()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true };
        consumer.SetAssignment(partition);
        consumer.Enqueue(Enumerable.Range(0, 5).Select(offset => CreateResult(partition, offset)).ToArray());
        var transactions = new FakeTransactions();
        transactions.CommitFailures.Enqueue(new InvalidOperationException("commit failed"));
        var control = new PartitionedProcessingControl();
        TaskCompletionSource firstPass = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                if (message.Offset == 4)
                {
                    firstPass.TrySetResult();
                }

                return ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions, TimeSpan.FromMinutes(5), control: control),
            cts.Token).AsTask();

        await firstPass.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Assert.That(async () => await control.SeekAsync(
                new TopicPartitionOffset(partition.Topic, partition.Partition, 3), cts.Token).ConfigureAwait(false))
            .Throws<InvalidOperationException>().WithMessage("commit failed");

        // The aborted output is produced again from the rewind position, not skipped by the seek.
        long[] seeks = consumer.SeekCalls.Select(offset => offset.Offset).ToArray();
        int abortedCount = transactions.AbortedCount;
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(seeks).IsEquivalentTo(new long[] { 0 });
        await Assert.That(abortedCount).IsEqualTo(1);
        transactions.AssertOutputMatchesOffsets(partition);
    }

    [Test]
    public async Task Transactional_BackwardSeekWithoutCompletedRecords_CommitsSeekTarget()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true, CommittedOffset = 5 };
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();
        var control = new PartitionedProcessingControl();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                return ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions, TimeSpan.FromMinutes(5), control: control),
            cts.Token).AsTask();

        await control.SeekAsync(new TopicPartitionOffset(partition.Topic, partition.Partition, 2), cts.Token)
            .ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        // With no completed record, the seek still moves the group's restart position back.
        await Assert.That(transactions.CommittedCount).IsEqualTo(1);
        FakeTransactions.FakeTransaction committed = await transactions.WaitForCommitAsync(offset: 2, cts.Token).ConfigureAwait(false);
        await Assert.That(committed.Offsets).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 2) });
        await Assert.That(committed.Produced).IsEmpty();
    }

    [Test]
    public async Task Transactional_RevokeCommitThatDoesNotFinish_AbortsWithinStopTimeout()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions { BlockCommits = true };
        TaskCompletionSource processed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                processed.TrySetResult();
                return ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions, TimeSpan.FromMinutes(5), stopTimeout: TimeSpan.FromMilliseconds(200)),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        // The member holds the revocation callback, so a stuck commit gives up after StopTimeout.
        await consumer.RevokeFromCoordinatorAsync(partition).WaitAsync(TimeSpan.FromSeconds(5), cts.Token)
            .ConfigureAwait(false);
        int committedCount = transactions.CommittedCount;
        int abortedCount = transactions.AbortedCount;
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(committedCount).IsEqualTo(0);
        await Assert.That(abortedCount).IsEqualTo(1);
    }

    [Test]
    public async Task Transactional_RevokeAbortThatDoesNotFinish_ReleasesRevokeAndEndsRun()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions { BlockCommits = true, BlockAborts = true };
        var outcomes = new List<PartitionedTransactionOutcome>();
        TaskCompletionSource processed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                transactions.Produce(message.Offset);
                processed.TrySetResult();
                return ValueTask.CompletedTask;
            },
            TransactionalOptions(transactions, TimeSpan.FromMinutes(5),
                stopTimeout: TimeSpan.FromMilliseconds(200), onTransactionCompleted: outcomes.Add),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        // The abort after a stuck revoke commit gets its own StopTimeout, then the run ends.
        await consumer.RevokeFromCoordinatorAsync(partition).WaitAsync(TimeSpan.FromSeconds(5), cts.Token)
            .ConfigureAwait(false);

        await Assert.That(async () => await runTask.WaitAsync(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false))
            .Throws<TimeoutException>()
            .WithMessageContaining("abort");
        await Assert.That(transactions.CommittedCount).IsEqualTo(0);
        await Assert.That(outcomes).IsEquivalentTo([PartitionedTransactionOutcome.Unknown]);
    }

    [Test]
    public async Task Transactional_CommitProcessedAsync_IsRejected()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var transactions = new FakeTransactions();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (context, _, cancellationToken) => context.CommitProcessedAsync(cancellationToken),
            TransactionalOptions(transactions),
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));

        await Assert.That(async () => await runTask.WaitAsync(cts.Token).ConfigureAwait(false))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Transactional_InvalidOptions_Throw()
    {
        var consumer = new TestConsumer();
        consumer.SetAssignment(new TopicPartition("topic-a", 0));
        PartitionedTransactionalProducer producer = new FakeTransactions().Producer;
        PartitionRecordProcessor<string, string> handler = static (_, _, _) => ValueTask.CompletedTask;

        await Assert.That(async () => await consumer.RunPartitionedAsync(
                handler,
                new PartitionedProcessingOptions { CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction }))
            .Throws<InvalidOperationException>();
        await Assert.That(async () => await consumer.RunPartitionedAsync(
                handler,
                new PartitionedProcessingOptions { TransactionalProducer = producer }))
            .Throws<InvalidOperationException>();
        await Assert.That(async () => await consumer.RunPartitionedAsync(
                handler,
                new PartitionedProcessingOptions
                {
                    CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
                    TransactionalProducer = producer,
                    ErrorPolicy = PartitionWorkerErrorPolicy.StopPartition
                }))
            .Throws<InvalidOperationException>();
        await Assert.That(async () => await consumer.RunPartitionedAsync(
                static (_, _) => ValueTask.CompletedTask,
                new PartitionedProcessingOptions
                {
                    CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
                    TransactionalProducer = producer
                }))
            .Throws<InvalidOperationException>();

        var groupless = new TestConsumer { HasConsumerGroup = false };
        groupless.SetAssignment(new TopicPartition("topic-a", 0));
        await Assert.That(async () => await groupless.RunPartitionedAsync(
                handler,
                new PartitionedProcessingOptions
                {
                    CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
                    TransactionalProducer = producer
                }))
            .Throws<InvalidOperationException>();
    }

    private static PartitionedProcessingOptions TransactionalOptions(
        FakeTransactions transactions,
        TimeSpan? commitInterval = null,
        PartitionedProcessingOrder ordering = PartitionedProcessingOrder.Partition,
        int maxConcurrentHandlersPerPartition = 1,
        IOffsetCommitObserver? observer = null,
        PartitionedProcessingControl? control = null,
        TimeSpan? stopTimeout = null,
        Action<PartitionedTransactionOutcome>? onTransactionCompleted = null,
        int maxHandlerBatchSize = 1,
        TimeSpan maxHandlerBatchWait = default)
    {
        return new()
        {
            Control = control,
            StopTimeout = stopTimeout ?? new PartitionedProcessingOptions().StopTimeout,
            CommitPolicy = PartitionCommitPolicy.CommitCompletedInTransaction,
            TransactionalProducer = transactions.Producer,
            CommitInterval = commitInterval ?? TimeSpan.FromMilliseconds(20),
            Ordering = ordering,
            MaxConcurrentHandlersPerPartition = maxConcurrentHandlersPerPartition,
            CommitObserver = observer,
            OnTransactionCompleted = onTransactionCompleted,
            MaxHandlerBatchSize = maxHandlerBatchSize,
            MaxHandlerBatchWait = maxHandlerBatchWait
        };
    }

    /// <summary>
    /// Records the output handlers produce into each transaction, the offsets each commit carries,
    /// and checks that committed output is exactly the records the committed offsets cover.
    /// </summary>
    private sealed class FakeTransactions
    {
        private readonly object _gate = new();
        private readonly List<FakeTransaction> _all = [];
        private FakeTransaction? _current;
        private TaskCompletionSource _changed = NewCompletionSource();

        public FakeTransactions()
        {
            Producer = new PartitionedTransactionalProducer(Begin);
        }

        public PartitionedTransactionalProducer Producer
        {
            get;
        }

        public Queue<Exception> CommitFailures
        {
            get;
        } = new();

        /// <summary>When set, commits never finish until their cancellation token fires.</summary>
        public bool BlockCommits
        {
            get; init;
        }

        public bool BlockAborts
        {
            get; init;
        }

        public int CommittedCount
        {
            get
            {
                lock (_gate)
                {
                    return _all.Count(transaction => transaction.Committed);
                }
            }
        }

        public int AbortedCount
        {
            get
            {
                lock (_gate)
                {
                    return _all.Count(transaction => transaction.Aborted);
                }
            }
        }

        public void Produce(long offset)
        {
            Produce(0, offset);
        }

        public void Produce(int partition, long offset)
        {
            lock (_gate)
            {
                if (_current is not { IsOpen: true } transaction)
                {
                    throw new InvalidOperationException("No transaction is open.");
                }

                transaction.Produced.Add((partition, offset));
            }
        }

        public long[] CommittedOutput(TopicPartition partition)
        {
            lock (_gate)
            {
                return _all.Where(transaction => transaction.Committed)
                    .SelectMany(transaction => transaction.Produced)
                    .Where(output => output.Partition == partition.Partition)
                    .Select(output => output.Offset)
                    .ToArray();
            }
        }

        /// <summary>Committed output is each record below the last committed offset, exactly once.</summary>
        public void AssertOutputMatchesOffsets(TopicPartition partition)
        {
            lock (_gate)
            {
                long committedOffset = 0L;
                foreach (FakeTransaction transaction in _all.Where(transaction => transaction.Committed))
                {
                    if (transaction.Offsets!.FirstOrDefault(offset => offset.Partition == partition.Partition) is { Topic: not null } offset)
                    {
                        committedOffset = offset.Offset;
                    }
                }

                long[] output = CommittedOutput(partition).Order().ToArray();
                long[] expected = Enumerable.Range(0, (int)committedOffset).Select(value => (long)value).ToArray();
                if (!output.SequenceEqual(expected))
                {
                    throw new InvalidOperationException(
                        $"Committed output [{string.Join(",", output)}] does not match committed offset {committedOffset} for partition {partition.Partition}.");
                }
            }
        }

        public Task<FakeTransaction> WaitForCommitAsync(long offset, CancellationToken cancellationToken)
        {
            return WaitForCommitAsync(new TopicPartition("topic-a", 0), offset, cancellationToken);
        }

        public async Task<FakeTransaction> WaitForCommitAsync(TopicPartition partition, long offset, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    FakeTransaction? committed = _all.FirstOrDefault(transaction => transaction.Committed
                        && transaction.Offsets!.Any(value => value.Partition == partition.Partition && value.Offset >= offset));
                    if (committed is not null)
                    {
                        return committed;
                    }

                    changed = _changed.Task;
                }

                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task WaitForAbortAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (_all.Any(transaction => transaction.Aborted))
                    {
                        return;
                    }

                    changed = _changed.Task;
                }

                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private IPartitionedTransaction Begin()
        {
            lock (_gate)
            {
                if (_current is { IsOpen: true })
                {
                    throw new InvalidOperationException("A transaction is already open.");
                }

                _current = new FakeTransaction(this);
                _all.Add(_current);
                return _current;
            }
        }

        private void Complete(FakeTransaction transaction, bool commit, IReadOnlyList<TopicPartitionOffset>? offsets, ConsumerGroupMetadata? metadata)
        {
            TaskCompletionSource changed;
            lock (_gate)
            {
                if (!transaction.IsOpen)
                {
                    throw new InvalidOperationException("The transaction already ended.");
                }

                if (commit && CommitFailures.TryDequeue(out Exception? failure))
                {
                    throw failure;
                }

                transaction.Offsets = offsets?.ToArray();
                transaction.Metadata = metadata;
                if (commit)
                {
                    transaction.Committed = true;
                }
                else
                {
                    transaction.Aborted = true;
                }

                changed = _changed;
                _changed = NewCompletionSource();
            }

            changed.TrySetResult();
        }

        public sealed class FakeTransaction(FakeTransactions owner) : IPartitionedTransaction
        {
            public List<(int Partition, long Offset)> Produced
            {
                get;
            } = [];

            public TopicPartitionOffset[]? Offsets
            {
                get; set;
            }

            public ConsumerGroupMetadata? Metadata
            {
                get; set;
            }

            public bool Committed
            {
                get; set;
            }

            public bool Aborted
            {
                get; set;
            }

            public bool IsOpen => !Committed && !Aborted;

            public async ValueTask CommitAsync(
                IReadOnlyList<TopicPartitionOffset> offsets,
                ConsumerGroupMetadata consumerGroupMetadata,
                CancellationToken cancellationToken)
            {
                if (owner.BlockCommits)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }

                owner.Complete(this, commit: true, offsets, consumerGroupMetadata);
            }

            public async ValueTask AbortAsync(CancellationToken cancellationToken)
            {
                if (owner.BlockAborts)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }

                owner.Complete(this, commit: false, offsets: null, metadata: null);
            }
        }
    }
}
