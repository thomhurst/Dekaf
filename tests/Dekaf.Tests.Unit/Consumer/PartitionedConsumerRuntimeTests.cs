using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.Telemetry;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class PartitionedConsumerRuntimeTests
{
    [Test]
    public async Task CommitTestConsumer_CancelledBeforeCompletedWait_DoesNotRecordCommit()
    {
        using var cancellation = new CancellationTokenSource();
        var consumer = new TestConsumer
        {
            CommitStarted = new TaskCompletionSource(),
            ReleaseCommit = new TaskCompletionSource()
        };
        // Execute on the commit's stack: cancellation and release both happen
        // after its initial token check but before it reaches WaitAsync.
        Task shutdown = consumer.CommitStarted.Task.ContinueWith(_ =>
        {
            cancellation.Cancel();
            consumer.ReleaseCommit.SetResult();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        await Assert.That(async () => await consumer.CommitAsync(
            [new TopicPartitionOffset("topic", 0, 1)], cancellation.Token))
            .Throws<OperationCanceledException>();
        await shutdown;
        await Assert.That(consumer.CommitCalls).IsEmpty();
    }

    [Test]
    public async Task StoreOffsets_LegacyConsumerFallback_AcceptsStructBackedList()
    {
        var implementation = new TestConsumer();
        IKafkaConsumer<string, string> consumer = implementation;
        TopicPartitionOffset[] expected =
        [
            new("topic-a", 0, 10),
            new("topic-a", 1, 20)
        ];

        consumer.StoreOffsets(new StructOffsetList(expected));

        await Assert.That(implementation.StoredOffsets).IsEquivalentTo(expected);
    }

    [Test]
    public async Task StoreOffsets_LegacyConsumerFallback_ValidatesBeforeMutation()
    {
        var implementation = new TestConsumer();
        IKafkaConsumer<string, string> consumer = implementation;
        var offsets = new StructOffsetList(
        [
            new TopicPartitionOffset("topic-a", 0, 10),
            new TopicPartitionOffset("", 1, 20)
        ]);

        await Assert.That(() => consumer.StoreOffsets(offsets)).Throws<ArgumentException>();
        await Assert.That(implementation.StoredOffsets).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoreOffsets_LegacyConsumerArrayOrSpan_ValidatesBeforeMutation(bool useSpan)
    {
        var consumer = new TestConsumer();
        TopicPartitionOffset[] offsets = [new("topic-a", 0, 10), new("", 1, 20)];

        await Assert.That(() => StoreArrayOrSpan(consumer, offsets, useSpan)).Throws<ArgumentException>();
        await Assert.That(consumer.StoredOffsets).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoreOffsets_LegacyConsumerArrayOrSpan_ForwardsDuplicatePartitionInOrderWithEpochs(bool useSpan)
    {
        var consumer = new TestConsumer();
        var first = new TopicPartitionOffset("topic-a", 0, 20, 3);
        var second = new TopicPartitionOffset("topic-a", 0, 10, 4);

        StoreArrayOrSpan(consumer, [first, second], useSpan);

        await Assert.That(consumer.StoredOffsets.Count).IsEqualTo(2);
        await Assert.That(consumer.StoredOffsets[0]).IsEqualTo(first);
        await Assert.That(consumer.StoredOffsets[1]).IsEqualTo(second);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StoreOffsets_LegacyConsumerArrayOrSpan_EmptyInputStoresNothing(bool useSpan)
    {
        var consumer = new TestConsumer();

        StoreArrayOrSpan(consumer, [], useSpan);

        await Assert.That(consumer.StoredOffsets).IsEmpty();
    }

    private static void StoreArrayOrSpan(IKafkaConsumer<string, string> consumer, TopicPartitionOffset[] offsets, bool useSpan)
    {
        if (useSpan)
        {
            consumer.StoreOffsets((ReadOnlySpan<TopicPartitionOffset>)offsets);
        }
        else
        {
            consumer.StoreOffsets(offsets);
        }
    }

    [Test]
    public async Task GetCommittedOffsetsAsync_LegacyConsumer_ThrowsNotSupportedException()
    {
        IKafkaConsumer<string, string> consumer = new TestConsumer();

        Action act = () => _ = consumer.GetCommittedOffsetsAsync([]);

        await Assert.That(act).Throws<NotSupportedException>();
    }

    [Test]
    public async Task RunPartitionedAsync_RoutesAssignedPartitionsInOrderAndConcurrently()
    {
        var firstPartition = new TopicPartition("topic-a", 0);
        var secondPartition = new TopicPartition("topic-a", 1);
        var consumer = new TestConsumer();
        consumer.SetAssignment(firstPartition, secondPartition);

        var processed = new ConcurrentDictionary<TopicPartition, List<long>>();
        TaskCompletionSource firstPartitionStarted = NewCompletionSource();
        TaskCompletionSource releaseFirstPartition = NewCompletionSource();
        TaskCompletionSource secondPartitionProcessed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    if (context.TopicPartition == firstPartition && message.Offset == 0)
                    {
                        firstPartitionStarted.SetResult();
                        await releaseFirstPartition.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    List<long> offsets = processed.GetOrAdd(context.TopicPartition, static _ => []);
                    lock (offsets)
                    {
                        offsets.Add(message.Offset);
                    }

                    context.MarkProcessed(message);

                    if (context.TopicPartition == secondPartition)
                    {
                        secondPartitionProcessed.SetResult();
                    }
                }
            },
            new PartitionedProcessingOptions { MaxBufferedRecordsPerPartition = 4 },
            cts.Token).AsTask();

        consumer.Enqueue(
            CreateResult(firstPartition, 0),
            CreateResult(firstPartition, 1),
            CreateResult(secondPartition, 0));

        await firstPartitionStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await secondPartitionProcessed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        releaseFirstPartition.SetResult();

        await Assert.That(() => Snapshot(processed, firstPartition))
            .Eventually(offsets => offsets.IsEquivalentTo(new long[] { 0, 1 }), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    [Arguments(16)]
    [Arguments(8192)]
    public async Task LargeFetch_ReservesCompletionStorageInBoundedChunks(int queueCapacity)
    {
        const int Count = 4098;
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        ConsumeResult<string, string>[] records = Enumerable.Range(0, Count).Select(index => CreateResult(partition, index * 2L)).ToArray();
        consumer.Enqueue(records);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int processed = 0;
        int largestReservation = 0;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task running = consumer.RunPartitionedAsync(async (context, token) =>
        {
            await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(token))
            {
                largestReservation = Math.Max(largestReservation, message.ProcessingBatch!.Nodes!.Length);
                context.MarkProcessed(message);
                if (++processed == Count)
                {
                    completed.TrySetResult();
                }
            }
        }, new PartitionedProcessingOptions
        {
            MaxBufferedRecordsPerPartition = queueCapacity,
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
        }, cancellation.Token).AsTask();
        try
        {
            await completed.Task.WaitAsync(cancellation.Token);
        }
        finally
        {
            await StopRuntimeAsync(cancellation, running);
        }

        await Assert.That(processed).IsEqualTo(Count);
        await Assert.That(largestReservation).IsLessThanOrEqualTo(1024);
        await Assert.That(consumer.CommitCalls.Single().Single().Offset).IsEqualTo((Count - 1) * 2L + 1);
    }

    [Test]
    public async Task RunPartitionedAsync_RoutesViaConsumeBatchAsync()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var processed = new ConcurrentBag<long>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    processed.Add(message.Offset);
                    context.MarkProcessed(message);
                }
            },
            new PartitionedProcessingOptions { MaxBufferedRecordsPerPartition = 8 },
            cts.Token).AsTask();

        consumer.Enqueue(
            CreateResult(partition, 0),
            CreateResult(partition, 1),
            CreateResult(partition, 2));

        await Assert.That(() => processed.Count)
            .Eventually(count => count.IsEqualTo(3), TimeSpan.FromSeconds(5));

        await Assert.That(consumer.ConsumeOneCalls).IsEqualTo(0);
        await Assert.That(consumer.ConsumeBatchCalls).IsGreaterThan(0);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_PauseResumeWhenLaneIsFull()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource processorStarted = NewCompletionSource();
        TaskCompletionSource allowRead = NewCompletionSource();
        var processed = new ConcurrentBag<long>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                processorStarted.SetResult();
                await allowRead.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    processed.Add(message.Offset);
                    context.MarkProcessed(message);
                }
            },
            new PartitionedProcessingOptions { MaxBufferedRecordsPerPartition = 1 },
            cts.Token).AsTask();

        await processorStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        consumer.Enqueue(CreateResult(partition, 0), CreateResult(partition, 1));

        await Assert.That(() => consumer.PauseCalls.Count)
            .Eventually(count => count.IsGreaterThanOrEqualTo(1), TimeSpan.FromSeconds(5));

        allowRead.SetResult();

        await Assert.That(() => consumer.ResumeCalls.Count)
            .Eventually(count => count.IsGreaterThanOrEqualTo(1), TimeSpan.FromSeconds(5));
        await Assert.That(() => processed.Count)
            .Eventually(count => count.IsEqualTo(2), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task PartitionLane_DoesNotSignalCapacityWhenNotPreviouslyFull()
    {
        var partition = new TopicPartition("topic-a", 0);
        int callbacks = 0;
        PartitionLane<string, string> lane = CreateLane(
            partition,
            capacity: 4,
            _ => Interlocked.Increment(ref callbacks));

        for (int offset = 0; offset < 3; offset++)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateResult(partition, offset))).IsTrue();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ReadLaneMessagesAsync(lane, count: 3, cts.Token).ConfigureAwait(false);

        await Assert.That(Volatile.Read(ref callbacks)).IsEqualTo(0);
    }

    [Test]
    public async Task PartitionLane_SignalsCapacityOnceWhenFullLaneHasRoom()
    {
        var partition = new TopicPartition("topic-a", 0);
        int callbacks = 0;
        PartitionLane<string, string> lane = CreateLane(
            partition,
            capacity: 4,
            _ => Interlocked.Increment(ref callbacks));

        for (int offset = 0; offset < 4; offset++)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateResult(partition, offset))).IsTrue();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ReadLaneMessagesAsync(lane, count: 4, cts.Token).ConfigureAwait(false);

        await Assert.That(Volatile.Read(ref callbacks)).IsEqualTo(1);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokedPartitionStopsRoutingAndCommitsProcessedOnly()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource processorStarted = NewCompletionSource();
        TaskCompletionSource processedFirst = NewCompletionSource();
        var processed = new ConcurrentBag<long>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                processorStarted.SetResult();
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    processed.Add(message.Offset);
                    context.MarkProcessed(message);
                    processedFirst.TrySetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                MaxBufferedRecordsPerPartition = 4,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
            },
            cts.Token).AsTask();

        await processorStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        consumer.Enqueue(CreateResult(partition, 0));
        await processedFirst.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        consumer.SetAssignment();
        consumer.Enqueue(CreateResult(partition, 1));

        await Assert.That(() => consumer.CommitCalls.SelectMany(static offsets => offsets).ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) }), TimeSpan.FromSeconds(5));

        await Task.Delay(250, cts.Token).ConfigureAwait(false);
        await Assert.That(processed.ToArray()).IsEquivalentTo(new long[] { 0 });

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_StopPolicyCancelCancelsActiveWorkers()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource started = NewCompletionSource();
        TaskCompletionSource cancelled = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (_, cancellationToken) =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled.SetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                StopPolicy = PartitionStopPolicy.Cancel,
                StopTimeout = TimeSpan.FromSeconds(5)
            },
            cts.Token).AsTask();

        await started.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await cts.CancelAsync().ConfigureAwait(false);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await runTask.ConfigureAwait(false));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_ProcessorFailurePropagates()
    {
        var consumer = new TestConsumer();
        consumer.SetAssignment(new TopicPartition("topic-a", 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.That(async () => await consumer.RunPartitionedAsync<string, string>(
                (_, _) => throw new InvalidOperationException("worker failed"),
                cancellationToken: cts.Token))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RunPartitionedAsync_LostPartitionCancelsWithoutCommit()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource processorStarted = NewCompletionSource();
        TaskCompletionSource processed = NewCompletionSource();
        TaskCompletionSource stopped = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                processorStarted.SetResult();
                try
                {
                    await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                    {
                        context.MarkProcessed(message);
                        processed.SetResult();
                    }
                }
                finally
                {
                    stopped.SetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                StopPolicy = PartitionStopPolicy.Drain
            },
            cts.Token).AsTask();

        await processorStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        consumer.LoseFromCoordinator(partition);

        await stopped.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Assert.That(consumer.CommitCalls).IsEmpty();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RapidReassignRestartsPartitionLane()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        int starts = 0;
        TaskCompletionSource secondLaneStarted = NewCompletionSource();
        TaskCompletionSource processedAfterReassign = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                if (Interlocked.Increment(ref starts) == 2)
                {
                    secondLaneStarted.SetResult();
                }

                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    processedAfterReassign.SetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.UserManaged,
                StopPolicy = PartitionStopPolicy.Drain
            },
            cts.Token).AsTask();

        await Assert.That(() => Volatile.Read(ref starts))
            .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(5));

        await consumer.RevokeFromCoordinatorAsync(partition).ConfigureAwait(false);
        consumer.AssignFromCoordinator(partition);

        await secondLaneStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        consumer.Enqueue(CreateResult(partition, 1));
        await processedAfterReassign.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        await Assert.That(Volatile.Read(ref starts)).IsEqualTo(2);
        await Assert.That(consumer.CommitCalls).IsEmpty();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_AssignedCallbackAheadOfPublishedAssignment_KeepsLaneAndProcesses()
    {
        var existingPartition = new TopicPartition("topic-a", 0);
        var handedOffPartition = new TopicPartition("topic-a", 1);
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true };
        consumer.SetAssignment(existingPartition);

        int handedOffStarts = 0;
        int handedOffStops = 0;
        TaskCompletionSource handedOffStarted = NewCompletionSource();
        var processed = new ConcurrentQueue<long>();
        TaskCompletionSource processedHandedOff = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                if (context.TopicPartition != handedOffPartition)
                {
                    await foreach (ConsumeResult<string, string> _ in context.Messages.WithCancellation(cancellationToken))
                    {
                    }

                    return;
                }

                Interlocked.Increment(ref handedOffStarts);
                handedOffStarted.TrySetResult();
                try
                {
                    await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                    {
                        processed.Enqueue(message.Offset);
                        context.MarkProcessed(message);
                        processedHandedOff.TrySetResult();
                    }
                }
                finally
                {
                    Interlocked.Increment(ref handedOffStops);
                }
            },
            new PartitionedProcessingOptions(),
            cts.Token).AsTask();

        await Assert.That(() => consumer.AssignmentReads)
            .Eventually(reads => reads.IsGreaterThanOrEqualTo(1), TimeSpan.FromSeconds(5));

        // A heartbeat hands the partition over: the callback runs before the consumer
        // publishes the partition in Partitions.Assignment.
        consumer.FireAssignedBeforePublication(handedOffPartition);
        await handedOffStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        // Let idle assignment syncs read the stale snapshot.
        int readsAfterCallback = consumer.AssignmentReads;
        await Assert.That(() => consumer.AssignmentReads)
            .Eventually(reads => reads.IsGreaterThanOrEqualTo(readsAfterCallback + 3), TimeSpan.FromSeconds(5));
        await Assert.That(Volatile.Read(ref handedOffStops)).IsEqualTo(0);

        consumer.SetAssignment(existingPartition, handedOffPartition);
        consumer.Enqueue(CreateResult(handedOffPartition, 0), CreateResult(handedOffPartition, 1));

        await processedHandedOff.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Assert.That(() => processed.ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new long[] { 0, 1 }), TimeSpan.FromSeconds(5));
        await Assert.That(Volatile.Read(ref handedOffStarts)).IsEqualTo(1);
        await Assert.That(Volatile.Read(ref handedOffStops)).IsEqualTo(0);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_AssignedCallbackAheadOfPublication_ThenRevoked_StopsLane()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true };

        int starts = 0;
        int stops = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                Interlocked.Increment(ref starts);
                try
                {
                    await foreach (ConsumeResult<string, string> _ in context.Messages.WithCancellation(cancellationToken))
                    {
                    }
                }
                finally
                {
                    Interlocked.Increment(ref stops);
                }
            },
            new PartitionedProcessingOptions(),
            cts.Token).AsTask();

        await Assert.That(() => consumer.AssignmentReads)
            .Eventually(reads => reads.IsGreaterThanOrEqualTo(1), TimeSpan.FromSeconds(5));

        // The assignment is superseded before the consumer ever publishes it.
        consumer.FireAssignedBeforePublication(partition);
        await Assert.That(() => Volatile.Read(ref starts))
            .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(5));

        await consumer.FireRevokedBeforePublicationAsync(partition).ConfigureAwait(false);
        await Assert.That(() => Volatile.Read(ref stops))
            .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(5));

        int readsAfterRevoke = consumer.AssignmentReads;
        await Assert.That(() => consumer.AssignmentReads)
            .Eventually(reads => reads.IsGreaterThanOrEqualTo(readsAfterRevoke + 3), TimeSpan.FromSeconds(5));
        await Assert.That(Volatile.Read(ref starts)).IsEqualTo(1);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokedCallbackAheadOfPublishedAssignment_DoesNotRestartLane()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        int starts = 0;
        int stops = 0;
        TaskCompletionSource processedAfterReassign = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                Interlocked.Increment(ref starts);
                try
                {
                    await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                    {
                        context.MarkProcessed(message);
                        processedAfterReassign.TrySetResult();
                    }
                }
                finally
                {
                    Interlocked.Increment(ref stops);
                }
            },
            new PartitionedProcessingOptions(),
            cts.Token).AsTask();

        await Assert.That(() => Volatile.Read(ref starts))
            .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(5));

        // OnPartitionsRevoked runs while Partitions.Assignment still holds the partition.
        await consumer.FireRevokedBeforePublicationAsync(partition).ConfigureAwait(false);
        await Assert.That(() => Volatile.Read(ref stops))
            .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(5));

        int readsAfterRevoke = consumer.AssignmentReads;
        await Assert.That(() => consumer.AssignmentReads)
            .Eventually(reads => reads.IsGreaterThanOrEqualTo(readsAfterRevoke + 3), TimeSpan.FromSeconds(5));
        await Assert.That(Volatile.Read(ref starts)).IsEqualTo(1);

        consumer.SetAssignment();
        consumer.AssignFromCoordinator(partition);
        consumer.Enqueue(CreateResult(partition, 0));

        await processedAfterReassign.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Assert.That(Volatile.Read(ref starts)).IsEqualTo(2);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_BatchForAssignedPartitionWithoutLane_StartsLane()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true };

        var processed = new ConcurrentQueue<long>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    processed.Enqueue(message.Offset);
                    context.MarkProcessed(message);
                }
            },
            new PartitionedProcessingOptions(),
            cts.Token).AsTask();

        await Assert.That(() => consumer.AssignmentReads)
            .Eventually(reads => reads.IsGreaterThanOrEqualTo(1), TimeSpan.FromSeconds(5));

        // No callback reaches the runtime (it ran before registration), and records are
        // ready the moment the assignment is published, so the runtime is never idle.
        consumer.SetAssignmentAndEnqueue(
            [partition],
            CreateResult(partition, 0),
            CreateResult(partition, 1));

        await Assert.That(() => processed.ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new long[] { 0, 1 }), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_IgnoreBackoffPausesFailedPartitionSoHealthyPartitionsAreDelivered()
    {
        var failingPartition = new TopicPartition("topic-a", 0);
        var healthyPartition = new TopicPartition("topic-a", 1);
        var consumer = new TestConsumer { RedeliverUnenumeratedBatches = true };
        consumer.SetAssignment(failingPartition, healthyPartition);

        int failingAttempts = 0;
        TaskCompletionSource healthyProcessed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                if (context.TopicPartition == failingPartition)
                {
                    Interlocked.Increment(ref failingAttempts);
                    throw new InvalidOperationException("still failing");
                }

                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    healthyProcessed.TrySetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                IgnoreRestartBackoff = TimeSpan.FromSeconds(30),
                IgnoreRestartBackoffMax = TimeSpan.FromSeconds(30)
            },
            cts.Token).AsTask();

        await Assert.That(() => consumer.Paused.Contains(failingPartition))
            .Eventually(paused => paused.IsTrue(), TimeSpan.FromSeconds(5));

        // The failed partition's batch is queued first. Without a lane it is never
        // enumerated, so it would be re-yielded ahead of the healthy partition.
        consumer.Enqueue(CreateResult(failingPartition, 0), CreateResult(healthyPartition, 0));

        await healthyProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
        await Assert.That(Volatile.Read(ref failingAttempts)).IsEqualTo(1);
        await Assert.That(consumer.Paused.Contains(failingPartition)).IsTrue();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
        await Assert.That(consumer.Paused).IsEmpty();
    }

    [Test]
    public async Task RunPartitionedAsync_StopPartitionPausesUntilPartitionLeavesAssignment()
    {
        var partition = new TopicPartition("topic-a", 0);
        var loggerFactory = new CapturingLoggerFactory();
        var consumer = new TestConsumer { LoggerFactory = loggerFactory };
        consumer.SetAssignment(partition);

        int attempts = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync<string, string>(
            (_, _) =>
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("partition failed");
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.StopPartition
            },
            cts.Token).AsTask();

        await Assert.That(() => Volatile.Read(ref attempts))
            .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(5));
        await Assert.That(() => consumer.Paused.Contains(partition))
            .Eventually(paused => paused.IsTrue(), TimeSpan.FromSeconds(5));
        await Assert.That(() => loggerFactory.Entries.Any(
                static entry => entry.LogLevel == LogLevel.Warning
                    && entry.Exception is InvalidOperationException
                    && entry.Message.Contains("pausing partition", StringComparison.Ordinal)))
            .Eventually(logged => logged.IsTrue(), TimeSpan.FromSeconds(5));

        await consumer.RevokeFromCoordinatorAsync(partition).ConfigureAwait(false);
        consumer.AssignFromCoordinator(partition);

        await Assert.That(() => Volatile.Read(ref attempts))
            .Eventually(count => count.IsEqualTo(2), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_IgnoreRestartsPartitionLane()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        int attempts = 0;
        TaskCompletionSource processed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new InvalidOperationException("ignored failure");
                }

                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    processed.SetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore
            },
            cts.Token).AsTask();

        await Assert.That(() => Volatile.Read(ref attempts))
            .Eventually(count => count.IsEqualTo(2), TimeSpan.FromSeconds(5));

        consumer.Enqueue(CreateResult(partition, 0));

        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        // The partition is held paused only for the restart backoff.
        await Assert.That(consumer.Paused.Contains(partition)).IsFalse();
        await Assert.That(consumer.ResumeCalls.Any(calls => calls.Contains(partition))).IsTrue();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_IgnoreRedeliversRecordsQueuedBehindTheFailedRecord()
    {
        var failing = new TopicPartition("topic-a", 0);
        var probe = new TopicPartition("topic-a", 1);
        var consumer = new TestConsumer();
        consumer.SetAssignment(failing, probe);
        consumer.Enqueue(Enumerable.Range(0, 10).Select(offset => CreateResult(failing, offset)).ToArray());

        int attempts = 0;
        TaskCompletionSource failingRecordReceived = NewCompletionSource();
        TaskCompletionSource releaseFailure = NewCompletionSource();
        TaskCompletionSource probeProcessed = NewCompletionSource();
        TaskCompletionSource redeliveredAll = NewCompletionSource();
        var redelivered = new ConcurrentQueue<long>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                if (context.TopicPartition == probe)
                {
                    await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                    {
                        context.MarkProcessed(message);
                        probeProcessed.TrySetResult();
                    }

                    return;
                }

                if (Interlocked.Increment(ref attempts) == 1)
                {
                    await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                    {
                        failingRecordReceived.TrySetResult();
                        await releaseFailure.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        throw new InvalidOperationException($"ignored failure at offset {message.Offset}");
                    }
                }

                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    redelivered.Enqueue(message.Offset);
                    context.MarkProcessed(message);
                    if (message.Offset == 9)
                    {
                        redeliveredAll.TrySetResult();
                    }
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
            },
            cts.Token).AsTask();

        await failingRecordReceived.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        // The runtime routes one batch at a time, so once the probe partition's later batch is
        // processed, offsets 1-9 are queued in the failing lane behind the record it holds.
        consumer.Enqueue(CreateResult(probe, 0));
        await probeProcessed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        releaseFailure.SetResult();

        await redeliveredAll.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(redelivered.ToArray()).IsEquivalentTo(Enumerable.Range(1, 9).Select(offset => (long)offset).ToArray());
        await Assert.That(consumer.SeekCalls.Select(offset => (offset.Topic, offset.Partition, offset.Offset)).ToArray())
            .IsEquivalentTo(new[] { (failing.Topic, failing.Partition, 1L) });
        await Assert.That(consumer.CommitCalls.SelectMany(offsets => offsets)
                .Where(offset => offset.Partition == failing.Partition)
                .Max(offset => offset.Offset))
            .IsEqualTo(10);
    }

    [Test]
    public async Task RunPartitionedAsync_IgnoreSkipsOnlyRecordsTheFailedProcessorReceived()
    {
        // A one-record queue makes the router hold enumerated records while the lane fails, so
        // the rewind covers both records left in the lane and records the router still holds.
        const int RecordCount = 20;
        const long FailingOffset = 2;
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        consumer.Enqueue(Enumerable.Range(0, RecordCount).Select(offset => CreateResult(partition, offset)).ToArray());

        int attempts = 0;
        TaskCompletionSource redeliveredAll = NewCompletionSource();
        var redelivered = new ConcurrentQueue<long>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                bool firstAttempt = Interlocked.Increment(ref attempts) == 1;
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    if (firstAttempt)
                    {
                        if (message.Offset == FailingOffset)
                        {
                            throw new InvalidOperationException("ignored failure");
                        }

                        context.MarkProcessed(message);
                        continue;
                    }

                    redelivered.Enqueue(message.Offset);
                    context.MarkProcessed(message);
                    if (message.Offset == RecordCount - 1)
                    {
                        redeliveredAll.TrySetResult();
                    }
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                MaxBufferedRecordsPerPartition = 1
            },
            cts.Token).AsTask();

        await redeliveredAll.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(redelivered.ToArray())
            .IsEquivalentTo(Enumerable.Range((int)FailingOffset + 1, RecordCount - (int)FailingOffset - 1)
                .Select(offset => (long)offset)
                .ToArray());
    }

    [Test]
    public async Task RunPartitionedAsync_IgnoreBacksOffAndLogsPersistentFailures()
    {
        var partition = new TopicPartition("topic-a", 0);
        var loggerFactory = new CapturingLoggerFactory();
        var consumer = new TestConsumer { LoggerFactory = loggerFactory };
        consumer.SetAssignment(partition);

        int attempts = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync<string, string>(
            (_, _) =>
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("still failing");
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                IgnoreRestartBackoff = TimeSpan.FromSeconds(30),
                IgnoreRestartBackoffMax = TimeSpan.FromSeconds(30)
            },
            cts.Token).AsTask();

        await Assert.That(() => Volatile.Read(ref attempts))
            .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(5));
        await Assert.That(() => loggerFactory.Entries.Any(
                static entry => entry.LogLevel == LogLevel.Warning
                    && entry.Exception is InvalidOperationException
                    && entry.Message.Contains("restarting after", StringComparison.Ordinal)
                    && entry.Message.Contains("attempt 1", StringComparison.Ordinal)))
            .Eventually(logged => logged.IsTrue(), TimeSpan.FromSeconds(5));

        await Task.Delay(100, cts.Token).ConfigureAwait(false);
        await Assert.That(Volatile.Read(ref attempts)).IsEqualTo(1);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_IgnoreBackoffDoesNotStallHealthyPartitions()
    {
        var failingPartition = new TopicPartition("topic-a", 0);
        var healthyPartition = new TopicPartition("topic-a", 1);
        var loggerFactory = new CapturingLoggerFactory();
        var consumer = new TestConsumer { LoggerFactory = loggerFactory };
        consumer.SetAssignment(failingPartition, healthyPartition);

        int failingAttempts = 0;
        TaskCompletionSource healthyProcessed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                if (context.TopicPartition == failingPartition)
                {
                    Interlocked.Increment(ref failingAttempts);
                    throw new InvalidOperationException("still failing");
                }

                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    healthyProcessed.TrySetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                IgnoreRestartBackoff = TimeSpan.FromSeconds(30),
                IgnoreRestartBackoffMax = TimeSpan.FromSeconds(30)
            },
            cts.Token).AsTask();

        await Assert.That(() => Volatile.Read(ref failingAttempts))
            .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(5));
        await Assert.That(() => loggerFactory.Entries.Any(
                static entry => entry.LogLevel == LogLevel.Warning
                    && entry.Message.Contains("restarting after", StringComparison.Ordinal)))
            .Eventually(logged => logged.IsTrue(), TimeSpan.FromSeconds(5));

        consumer.Enqueue(CreateResult(healthyPartition, 0));

        await healthyProcessed.Task.WaitAsync(TimeSpan.FromSeconds(2), cts.Token).ConfigureAwait(false);
        await Assert.That(Volatile.Read(ref failingAttempts)).IsEqualTo(1);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RejectsZeroIgnoreRestartBackoff()
    {
        var consumer = new TestConsumer();

        async Task Act()
        {
            await consumer.RunPartitionedAsync<string, string>(
                static (_, _) => ValueTask.CompletedTask,
                new PartitionedProcessingOptions
                {
                    ErrorPolicy = PartitionWorkerErrorPolicy.Ignore,
                    IgnoreRestartBackoff = TimeSpan.Zero
                });
        }

        await Assert.That(Act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task RunPartitionedAsync_RejectsZeroKeyHandlerConcurrency()
    {
        var consumer = new TestConsumer();

        async Task Act()
        {
            await consumer.RunPartitionedAsync(
                static (_, _, _) => ValueTask.CompletedTask,
                new PartitionedProcessingOptions
                {
                    Ordering = PartitionedProcessingOrder.Key,
                    MaxConcurrentHandlersPerPartition = 0
                });
        }

        await Assert.That(Act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task RunPartitionedBatchesAsync_RejectsZeroHandlerBatchSize()
    {
        var consumer = new TestConsumer();

        async Task Act()
        {
            await consumer.RunPartitionedBatchesAsync(
                static (_, _, _) => ValueTask.CompletedTask,
                new PartitionedProcessingOptions
                {
                    MaxHandlerBatchSize = 0
                });
        }

        await Assert.That(Act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(-1L)] // One tick below zero, not Timeout.InfiniteTimeSpan
    [Arguments((uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond + 1)]
    [Arguments(60 * TimeSpan.TicksPerDay)]
    [Arguments(long.MaxValue)]
    public async Task RunPartitioned_InvalidStopTimeout_ThrowsBeforeReading(long ticks)
    {
        var consumer = new TestConsumer();
        consumer.SetAssignment(new TopicPartition("topic-a", 0));
        var options = new PartitionedProcessingOptions { StopTimeout = TimeSpan.FromTicks(ticks) };

        Func<Task>[] runs =
        [
            async () => await consumer.RunPartitionedAsync<string, string>(static (_, _) => ValueTask.CompletedTask, options),
            async () => await consumer.RunPartitionedAsync(static (_, _, _) => ValueTask.CompletedTask, options),
            async () => await consumer.RunPartitionedBatchesAsync(static (_, _, _) => ValueTask.CompletedTask, options)
        ];

        foreach (Func<Task> run in runs)
        {
            ArgumentOutOfRangeException? exception = await Assert.That(run).Throws<ArgumentOutOfRangeException>();
            await Assert.That(exception!.ParamName).IsEqualTo(nameof(PartitionedProcessingOptions.StopTimeout));
        }

        await Assert.That(consumer.ConsumeOneCalls + consumer.ConsumeBatchCalls).IsEqualTo(0);
    }

    [Test]
    public async Task PartitionedProcessingOptions_ZeroStopTimeout_IsValid()
    {
        var options = new PartitionedProcessingOptions { StopTimeout = TimeSpan.Zero };

        await Assert.That(options.Validate).ThrowsNothing();
    }

    [Test]
    [MatrixDataSource]
    public async Task RunPartitionedAsync_LongestStopTimeouts_CommitRunningRecordOnStop(
        [Matrix(-1L, uint.MaxValue - 1L)] long milliseconds,
        [Matrix(PartitionStopPolicy.Drain, PartitionStopPolicy.Cancel)] PartitionStopPolicy stopPolicy,
        [Matrix(true, false)] bool revoke)
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        TaskCompletionSource started = NewCompletionSource();
        TaskCompletionSource stopRequested = NewCompletionSource();
        TaskCompletionSource release = NewCompletionSource();

        using var cts = new CancellationTokenSource();
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                using CancellationTokenRegistration registration =
                    context.StopRequestedToken.Register(() => stopRequested.TrySetResult());
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    started.SetResult();
                    await release.Task;
                    context.MarkProcessed(message);
                }
            },
            new PartitionedProcessingOptions
            {
                StopPolicy = stopPolicy,
                StopTimeout = TimeSpan.FromMilliseconds(milliseconds)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task stopping = revoke ? consumer.RevokeFromCoordinatorAsync(partition) : cts.CancelAsync();

        await stopRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));

        await StopRuntimeAsync(cts, runTask).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.CommitCalls.SelectMany(static offsets => offsets).Select(static offset => offset.Offset))
            .IsEquivalentTo([1L]);
    }

    [Test]
    public async Task PartitionedProcessingOptions_IgnoreRestartBackoffAboveTimerLimit_Throws()
    {
        var limit = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);
        var valid = new PartitionedProcessingOptions { IgnoreRestartBackoff = limit, IgnoreRestartBackoffMax = TimeSpan.MaxValue };
        var invalid = new PartitionedProcessingOptions
        {
            IgnoreRestartBackoff = limit + TimeSpan.FromTicks(1),
            IgnoreRestartBackoffMax = TimeSpan.MaxValue
        };

        await Assert.That(valid.Validate).ThrowsNothing();
        ArgumentOutOfRangeException? exception = await Assert.That(invalid.Validate).Throws<ArgumentOutOfRangeException>();
        await Assert.That(exception!.ParamName).IsEqualTo(nameof(PartitionedProcessingOptions.IgnoreRestartBackoff));
    }

    [Test]
    public async Task PartitionedProcessingOptions_UncappedIgnoreRestartDelay_StaysWithinTimerLimit()
    {
        var limit = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);
        var options = new PartitionedProcessingOptions { IgnoreRestartBackoffMax = TimeSpan.MaxValue };

        await Assert.That(options.GetIgnoreRestartDelay(1)).IsEqualTo(TimeSpan.FromMilliseconds(100));
        await Assert.That(options.GetIgnoreRestartDelay(2)).IsEqualTo(TimeSpan.FromMilliseconds(200));
        await Assert.That(options.GetIgnoreRestartDelay(26)).IsEqualTo(TimeSpan.FromMilliseconds(100L << 25));
        await Assert.That(options.GetIgnoreRestartDelay(27)).IsEqualTo(limit);
        await Assert.That(options.GetIgnoreRestartDelay(int.MaxValue)).IsEqualTo(limit);

        // Task.Delay validates the delay before it observes the cancelled token.
        await Assert.That(() =>
            {
                _ = Task.Delay(options.GetIgnoreRestartDelay(int.MaxValue), new CancellationToken(true));
            })
            .ThrowsNothing();
    }

    [Test]
    public async Task PartitionedProcessingOptions_IgnoreRestartDelay_StopsAtConfiguredMaximum()
    {
        var options = new PartitionedProcessingOptions();

        await Assert.That(options.GetIgnoreRestartDelay(6)).IsEqualTo(TimeSpan.FromMilliseconds(3200));
        await Assert.That(options.GetIgnoreRestartDelay(7)).IsEqualTo(TimeSpan.FromSeconds(5));
        await Assert.That(options.GetIgnoreRestartDelay(int.MaxValue)).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task RunPartitionedAsync_StopTimeoutOnRevokePropagates()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource started = NewCompletionSource();
        TaskCompletionSource release = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (_, _) =>
            {
                started.SetResult();
                await release.Task.ConfigureAwait(false);
            },
            new PartitionedProcessingOptions
            {
                StopTimeout = TimeSpan.FromMilliseconds(50)
            },
            cts.Token).AsTask();

        await started.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        consumer.SetAssignment();

        await Assert.ThrowsAsync<TimeoutException>(async () => await runTask.ConfigureAwait(false));
        release.SetResult();
    }

    [Test]
    public async Task RunPartitionedAsync_ShutdownCommitUsesStopTimeout()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer
        {
            CommitStarted = NewCompletionSource(),
            ReleaseCommit = NewCompletionSource()
        };
        consumer.SetAssignment(partition);

        TaskCompletionSource processorStarted = NewCompletionSource();
        TaskCompletionSource processed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                processorStarted.SetResult();
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    processed.SetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                StopTimeout = TimeSpan.FromMilliseconds(50)
            },
            cts.Token).AsTask();

        await processorStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        await cts.CancelAsync().ConfigureAwait(false);

        await consumer.CommitStarted!.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await runTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));

        consumer.ReleaseCommit!.SetResult();
    }

    [Test]
    public async Task TestConsumer_CancellationBeforeReleasedCommitWait_DoesNotRecordOffsets()
    {
        using var cancellation = new CancellationTokenSource();
        TaskCompletionSource release = NewCompletionSource();
        var consumer = new TestConsumer
        {
            ReleaseCommit = release,
            CommitStartedCallback = () =>
            {
                // Reproduce shutdown winning after CommitStarted is signaled but
                // before the fake observes an already-completed release task.
                cancellation.Cancel();
                release.SetResult();
            }
        };

        await Assert.That(async () => await consumer.CommitAsync(
                [new TopicPartitionOffset("cancelled-commit", 0, 1)], cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(consumer.CommitCalls).IsEmpty();
    }

    [Test]
    public async Task CommitProcessedAsync_CommitsCurrentPartitionOffset()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource processorStarted = NewCompletionSource();
        TaskCompletionSource committed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                processorStarted.SetResult();
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    await context.CommitProcessedAsync(cancellationToken).ConfigureAwait(false);
                    committed.SetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.UserManaged
            },
            cts.Token).AsTask();

        await processorStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        consumer.Enqueue(CreateResult(partition, 4, leaderEpoch: 7));

        await committed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        await Assert.That(consumer.CommitCalls.Single()).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 5, 7)
        ]);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_KeyOrderingHandlerFailurePropagates()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync<string, string>(
            static (_, _, _) => throw new InvalidOperationException("key handler failed"),
            new PartitionedProcessingOptions
            {
                Ordering = PartitionedProcessingOrder.Key,
                MaxConcurrentHandlersPerPartition = 2,
                MaxBufferedRecordsPerPartition = 8
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0, key: "a"));

        await Assert.That(async () => await runTask.WaitAsync(cts.Token).ConfigureAwait(false))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RunPartitionedAsync_KeyOrderingRunsDifferentKeysConcurrently()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource firstKeyStarted = NewCompletionSource();
        TaskCompletionSource releaseFirstKey = NewCompletionSource();
        TaskCompletionSource otherKeyProcessed = NewCompletionSource();
        TaskCompletionSource secondSameKeyStarted = NewCompletionSource();
        var processed = new ConcurrentDictionary<string, List<long>>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (_, message, cancellationToken) =>
            {
                string key = message.Key!;

                if (key == "a" && message.Offset == 0)
                {
                    firstKeyStarted.SetResult();
                    await releaseFirstKey.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (key == "a" && message.Offset == 1)
                {
                    secondSameKeyStarted.SetResult();
                }

                List<long> offsets = processed.GetOrAdd(key, static _ => []);
                lock (offsets)
                {
                    offsets.Add(message.Offset);
                }

                if (key == "b")
                {
                    otherKeyProcessed.SetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                Ordering = PartitionedProcessingOrder.Key,
                MaxConcurrentHandlersPerPartition = 2,
                MaxBufferedRecordsPerPartition = 8
            },
            cts.Token).AsTask();

        consumer.Enqueue(
            CreateResult(partition, 0, key: "a"),
            CreateResult(partition, 1, key: "a"),
            CreateResult(partition, 2, key: "b"));

        await firstKeyStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await otherKeyProcessed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Task.Delay(100, cts.Token).ConfigureAwait(false);

        await Assert.That(secondSameKeyStarted.Task.IsCompleted).IsFalse();

        releaseFirstKey.SetResult();
        await secondSameKeyStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        await Assert.That(() => Snapshot(processed, "a"))
            .Eventually(offsets => offsets.IsEquivalentTo(new long[] { 0, 1 }), TimeSpan.FromSeconds(5));
        await Assert.That(Snapshot(processed, "b")).IsEquivalentTo(new long[] { 2 });

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_KeyOrderingCommitsOnlyContiguousCompletedOffsets()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource firstKeyStarted = NewCompletionSource();
        TaskCompletionSource releaseFirstKey = NewCompletionSource();
        TaskCompletionSource otherKeyProcessed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (_, message, cancellationToken) =>
            {
                if (message.Key == "a")
                {
                    firstKeyStarted.SetResult();
                    await releaseFirstKey.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (message.Key == "b")
                {
                    otherKeyProcessed.SetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                Ordering = PartitionedProcessingOrder.Key,
                MaxConcurrentHandlersPerPartition = 2,
                MaxBufferedRecordsPerPartition = 8,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(50)
            },
            cts.Token).AsTask();

        consumer.Enqueue(
            CreateResult(partition, 0, key: "a"),
            CreateResult(partition, 1, key: "b"));

        await firstKeyStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await otherKeyProcessed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        await Task.Delay(250, cts.Token).ConfigureAwait(false);
        await Assert.That(consumer.CommitCalls).IsEmpty();

        releaseFirstKey.SetResult();

        await Assert.That(() => consumer.CommitCalls.SelectMany(static offsets => offsets).ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 2) }), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_KeyOrderingDrainsInFlightOnRevoke()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        TaskCompletionSource handlerStarted = NewCompletionSource();
        TaskCompletionSource releaseHandler = NewCompletionSource();
        TaskCompletionSource handlerFinished = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (_, _, cancellationToken) =>
            {
                handlerStarted.SetResult();
                await releaseHandler.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                handlerFinished.SetResult();
            },
            new PartitionedProcessingOptions
            {
                Ordering = PartitionedProcessingOrder.Key,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                StopTimeout = TimeSpan.FromSeconds(5)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0, leaderEpoch: 3, key: "a"));

        await handlerStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        Task revoked = consumer.RevokeFromCoordinatorAsync(partition);
        await Task.Delay(100, cts.Token).ConfigureAwait(false);

        await Assert.That(handlerFinished.Task.IsCompleted).IsFalse();
        await Assert.That(consumer.CommitCalls).IsEmpty();
        await Assert.That(revoked.IsCompleted).IsFalse();

        releaseHandler.SetResult();
        await handlerFinished.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await revoked.WaitAsync(cts.Token).ConfigureAwait(false);

        await Assert.That(() => consumer.CommitCalls.SingleOrDefault())
            .Eventually(offsets => offsets!.IsEquivalentTo(
            [
                new TopicPartitionOffset("topic-a", 0, 1, 3)
            ]), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokeCallbackReturnsOnlyAfterLaneDrainsAndCommits()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        (TaskCompletionSource handlerStarted, TaskCompletionSource releaseHandler, CancellationTokenSource cts, Task runTask) = StartBlockedDrainingRuntime(consumer, partition);
        using CancellationTokenSource _ = cts;

        await handlerStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        Task revoked = consumer.RevokeFromCoordinatorAsync(partition);
        await Task.Delay(100, cts.Token).ConfigureAwait(false);

        // The member releases the partition when the callback returns: it must not return
        // while the lane still processes the partition's records.
        await Assert.That(revoked.IsCompleted).IsFalse();
        await Assert.That(consumer.CommitCalls).IsEmpty();

        releaseHandler.SetResult();
        await revoked.WaitAsync(cts.Token).ConfigureAwait(false);

        // The runtime-managed commit was issued before the callback returned.
        await Assert.That(consumer.CommitCalls.SelectMany(static offsets => offsets).ToArray())
            .IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) });

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokeCallbackHonorsCallbackCancellation()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        (TaskCompletionSource handlerStarted, TaskCompletionSource releaseHandler, CancellationTokenSource cts, Task runTask) = StartBlockedDrainingRuntime(consumer, partition);
        using CancellationTokenSource _ = cts;
        using var callbackCancellation = new CancellationTokenSource();

        await handlerStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        Task revoked = consumer.RevokeFromCoordinatorAsync(callbackCancellation.Token, partition);
        await callbackCancellation.CancelAsync().ConfigureAwait(false);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await revoked.WaitAsync(cts.Token).ConfigureAwait(false));

        // The stop itself continues on the runtime loop.
        releaseHandler.SetResult();
        await Assert.That(() => consumer.CommitCalls.SelectMany(static offsets => offsets).ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) }), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokeCallbackDuringLeave_DoesNotWaitForDrain()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        (TaskCompletionSource handlerStarted, TaskCompletionSource releaseHandler, CancellationTokenSource cts, Task runTask) = StartBlockedDrainingRuntime(consumer, partition);
        using CancellationTokenSource _ = cts;

        await handlerStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        // A leave's revocation must not wait: the runtime's commit waits for the leave to finish.
        consumer.IsLeavingGroup = true;
        await consumer.RevokeFromCoordinatorAsync(partition).WaitAsync(cts.Token).ConfigureAwait(false);
        await Assert.That(consumer.CommitCalls).IsEmpty();

        releaseHandler.SetResult();
        await Assert.That(() => consumer.CommitCalls.SelectMany(static offsets => offsets).ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) }), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokeCallbackStopsRevokedLanesInParallel()
    {
        var slowPartition = new TopicPartition("topic-a", 0);
        var cancellablePartition = new TopicPartition("topic-a", 1);
        var consumer = new TestConsumer();
        consumer.SetAssignment(slowPartition, cancellablePartition);
        TaskCompletionSource slowStarted = NewCompletionSource();
        TaskCompletionSource releaseSlow = NewCompletionSource();
        TaskCompletionSource cancellableStarted = NewCompletionSource();
        TaskCompletionSource cancellableStopped = NewCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(CancellationToken.None))
                {
                    if (context.TopicPartition == slowPartition)
                    {
                        slowStarted.TrySetResult();
                        // Ignores cancellation, so this lane stops only when released.
                        await releaseSlow.Task.ConfigureAwait(false);
                        return;
                    }

                    cancellableStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        cancellableStopped.TrySetResult();
                    }
                }
            },
            new PartitionedProcessingOptions
            {
                StopPolicy = PartitionStopPolicy.Cancel,
                StopTimeout = TimeSpan.FromSeconds(20)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(slowPartition, 0), CreateResult(cancellablePartition, 0));
        await slowStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await cancellableStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        // The coordinator sends no heartbeat while the callback runs, so the revoked lanes stop
        // together: the second lane is cancelled while the first still runs, not after it.
        Task revoked = consumer.RevokeFromCoordinatorAsync(slowPartition, cancellablePartition);
        await cancellableStopped.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
        await Assert.That(revoked.IsCompleted).IsFalse();

        releaseSlow.SetResult();
        await revoked.WaitAsync(cts.Token).ConfigureAwait(false);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokeCallbackCommitsOnlyAfterEveryRevokedLaneStops()
    {
        var firstPartition = new TopicPartition("topic-a", 0);
        var secondPartition = new TopicPartition("topic-a", 1);
        var consumer = new TestConsumer();
        consumer.SetAssignment(firstPartition, secondPartition);
        TaskCompletionSource firstStarted = NewCompletionSource();
        TaskCompletionSource releaseFirst = NewCompletionSource();
        TaskCompletionSource firstStopped = NewCompletionSource();
        TaskCompletionSource secondStarted = NewCompletionSource();
        TaskCompletionSource releaseSecond = NewCompletionSource();
        TaskCompletionSource secondCommitted = NewCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                bool first = context.TopicPartition == firstPartition;
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    (first ? firstStarted : secondStarted).TrySetResult();
                    await (first ? releaseFirst : releaseSecond).Task.ConfigureAwait(false);
                    context.MarkProcessed(message);
                    if (!first)
                    {
                        // The runtime serves this commit only while it waits for a revoked lane.
                        await context.CommitProcessedAsync(cancellationToken).ConfigureAwait(false);
                        secondCommitted.TrySetResult();
                    }
                }

                if (first)
                {
                    firstStopped.TrySetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                StopPolicy = PartitionStopPolicy.Drain,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                StopTimeout = TimeSpan.FromSeconds(5)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(firstPartition, 0), CreateResult(secondPartition, 0));
        await firstStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await secondStarted.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        Task revoked = consumer.RevokeFromCoordinatorAsync(firstPartition, secondPartition);

        // The first lane stops while the second still drains. Its runtime commit must wait:
        // committing now would leave the second lane's handler commit unserved meanwhile.
        releaseFirst.SetResult();
        await firstStopped.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Task.Delay(100, cts.Token).ConfigureAwait(false);
        await Assert.That(consumer.CommitAttempts).IsEqualTo(0);
        await Assert.That(revoked.IsCompleted).IsFalse();

        releaseSecond.SetResult();
        await secondCommitted.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await revoked.WaitAsync(cts.Token).ConfigureAwait(false);

        // The handler's commit, then one runtime commit for the revoked lanes.
        await Assert.That(consumer.CommitCalls.Count).IsEqualTo(2);
        await Assert.That(consumer.CommitCalls[0]).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 1, 1) });
        await Assert.That(consumer.CommitCalls[1]).IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) });

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokeCallbackBoundsRuntimeCommitByStopTimeout()
    {
        var partition = new TopicPartition("topic-a", 0);
        // Never released: the commit finishes only when its cancellation token fires.
        var consumer = new TestConsumer { ReleaseCommit = NewCompletionSource() };
        consumer.SetAssignment(partition);
        TaskCompletionSource processed = NewCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    processed.TrySetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                StopPolicy = PartitionStopPolicy.Drain,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                StopTimeout = TimeSpan.FromMilliseconds(200)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        // The coordinator sends no heartbeat until the callback returns, so a stalled commit
        // must not hold it for the consumer's API timeout. The partition is released uncommitted.
        await consumer.RevokeFromCoordinatorAsync(partition).WaitAsync(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
        await Assert.That(consumer.CommitCalls).IsEmpty();
        await Assert.That(runTask.IsCompleted).IsFalse();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a Drain runtime whose handler holds the partition's first record until released.
    /// </summary>
    private static (TaskCompletionSource HandlerStarted, TaskCompletionSource ReleaseHandler, CancellationTokenSource Cancellation, Task RunTask)
        StartBlockedDrainingRuntime(TestConsumer consumer, TopicPartition partition)
    {
        TaskCompletionSource handlerStarted = NewCompletionSource();
        TaskCompletionSource releaseHandler = NewCompletionSource();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    handlerStarted.TrySetResult();
                    await releaseHandler.Task.ConfigureAwait(false);
                    context.MarkProcessed(message);
                }
            },
            new PartitionedProcessingOptions
            {
                StopPolicy = PartitionStopPolicy.Drain,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke,
                StopTimeout = TimeSpan.FromSeconds(5)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        return (handlerStarted, releaseHandler, cts, runTask);
    }

    [Test]
    public async Task KeyOrderedPartitionDispatcher_RemovesIdleLanesAfterProcessing()
    {
        var partition = new TopicPartition("topic-a", 0);
        var lane = new PartitionLane<string, string>(
            partition,
            capacity: 32,
            static (_, _) => ValueTask.CompletedTask,
            static _ =>
            {
            },
            static (_, exception) => throw exception);
        var context = new PartitionProcessorContext<string, string>(lane);
        int processedCount = 0;
        var dispatcher = new KeyOrderedPartitionDispatcher<string, string>(
            context,
            maxBatchSize: 1,
            maxConcurrentHandlers: 4,
            maxBufferedRecords: 32,
            (records, _) =>
            {
                for (int i = 0; i < records.Count; i++)
                {
                    context.MarkProcessed(records[i]);
                }

                Interlocked.Add(ref processedCount, records.Count);
                return ValueTask.CompletedTask;
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = dispatcher.RunAsync(cts.Token).AsTask();

        for (int i = 0; i < 20; i++)
        {
            lane.TryEnqueueForTest(CreateResult(partition, i, key: $"key-{i}"));
        }

        await Assert.That(() => Volatile.Read(ref processedCount))
            .Eventually(count => count.IsEqualTo(20), TimeSpan.FromSeconds(5));
        await Assert.That(() => dispatcher.LaneCount)
            .Eventually(count => count.IsEqualTo(0), TimeSpan.FromSeconds(5));

        await cts.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await runTask.ConfigureAwait(false));
    }

    [Test]
    public async Task RunPartitionedBatchesAsync_SingleRecordSnapshotsRemainIndependent()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var retained = new List<IReadOnlyList<ConsumeResult<string, string>>>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task running = consumer.RunPartitionedBatchesAsync((_, messages, _) =>
        {
            // Main's dispatcher lends the batch until the handler completes.
            retained.Add(messages.ToArray());
            if (retained.Count == 3)
            {
                completed.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }, new PartitionedProcessingOptions
        {
            Ordering = PartitionedProcessingOrder.Key,
            MaxHandlerBatchSize = 1,
            MaxConcurrentHandlersPerPartition = 1,
            CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
        }, cancellation.Token).AsTask();
        consumer.Enqueue(CreateResult(partition, 0), CreateResult(partition, 1), CreateResult(partition, 2));
        try
        {
            await completed.Task.WaitAsync(cancellation.Token);
        }
        finally
        {
            await StopRuntimeAsync(cancellation, running);
        }

        await Assert.That(retained.Count).IsEqualTo(3);
        for (int index = 0; index < retained.Count; index++)
        {
            await Assert.That(retained[index][0].Offset).IsEqualTo((long)index);
        }

        await Assert.That(ReferenceEquals(retained[0], retained[1])).IsFalse();
    }

    [Test]
    public async Task RunPartitionedBatchesAsync_ProcessesBatchesAndMarksOffsets()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        var batches = new ConcurrentQueue<long[]>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedBatchesAsync(
            (_, messages, _) =>
            {
                batches.Enqueue(messages.Select(static message => message.Offset).ToArray());
                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions
            {
                MaxHandlerBatchSize = 3,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
            },
            cts.Token).AsTask();

        consumer.Enqueue(
            CreateResult(partition, 0),
            CreateResult(partition, 1),
            CreateResult(partition, 2),
            CreateResult(partition, 3),
            CreateResult(partition, 4),
            CreateResult(partition, 5));

        await Assert.That(() => batches.Sum(static batch => batch.Length))
            .Eventually(count => count.IsEqualTo(6), TimeSpan.FromSeconds(5));
        await Assert.That(batches.Select(static batch => batch.Length).All(static length => length <= 3)).IsTrue();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);

        await Assert.That(consumer.CommitCalls.Single()).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 6)
        ]);
    }

    [Test]
    [Arguments(PartitionCommitPolicy.CommitCompletedOnRevoke)]
    [Arguments(PartitionCommitPolicy.CommitCompletedPeriodically)]
    public async Task RunPartitionedAsync_AutoCommitConsumerWithRuntimeManagedPolicy_Throws(
        PartitionCommitPolicy commitPolicy)
    {
        var consumer = new TestConsumer { OffsetCommitMode = OffsetCommitMode.Auto };
        var options = new PartitionedProcessingOptions { CommitPolicy = commitPolicy };

        await Assert.That(async () => await consumer.RunPartitionedAsync(
                static (_, _) => ValueTask.CompletedTask,
                options,
                CancellationToken.None))
            .Throws<InvalidOperationException>();

        await Assert.That(async () => await consumer.RunPartitionedAsync(
                static (PartitionRecordProcessorContext<string, string> _, ConsumeResult<string, string> _, CancellationToken _) => ValueTask.CompletedTask,
                options,
                CancellationToken.None))
            .Throws<InvalidOperationException>();

        await Assert.That(async () => await consumer.RunPartitionedBatchesAsync(
                static (_, _, _) => ValueTask.CompletedTask,
                options,
                CancellationToken.None))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(OffsetCommitMode.Auto, true, PartitionCommitPolicy.UserManaged)]
    [Arguments(OffsetCommitMode.Auto, false, PartitionCommitPolicy.CommitCompletedOnRevoke)]
    [Arguments(OffsetCommitMode.Auto, false, PartitionCommitPolicy.CommitCompletedPeriodically)]
    [Arguments(OffsetCommitMode.Manual, true, PartitionCommitPolicy.CommitCompletedOnRevoke)]
    public async Task RunPartitionedAsync_AllowedCommitModeCombination_DoesNotThrow(
        OffsetCommitMode offsetCommitMode,
        bool enableAutoOffsetStore,
        PartitionCommitPolicy commitPolicy)
    {
        var consumer = new TestConsumer
        {
            OffsetCommitMode = offsetCommitMode,
            EnableAutoOffsetStore = enableAutoOffsetStore
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions { CommitPolicy = commitPolicy },
            cts.Token).AsTask();

        await StopRuntimeAsync(cts, runTask);
    }

    [Test]
    public async Task RunPartitionedAsync_AutoCommitConsumerWithoutGroup_DoesNotThrow()
    {
        var consumer = new TestConsumer
        {
            OffsetCommitMode = OffsetCommitMode.Auto,
            EnableAutoOffsetStore = true,
            HasConsumerGroup = false
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically
            },
            cts.Token).AsTask();

        await StopRuntimeAsync(cts, runTask);
    }

    [Test]
    [Arguments(PartitionCommitPolicy.CommitCompletedOnRevoke)]
    [Arguments(PartitionCommitPolicy.CommitCompletedPeriodically)]
    public async Task RunPartitionedAsync_ConsumerWithoutGroup_SkipsRuntimeCommitsAndStopsCleanly(
        PartitionCommitPolicy commitPolicy)
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer { HasConsumerGroup = false };
        consumer.SetAssignment(partition);
        using var processed = new SemaphoreSlim(0);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            (_, _, _) =>
            {
                processed.Release();
                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions
            {
                CommitPolicy = commitPolicy,
                CommitInterval = TimeSpan.FromMilliseconds(1)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.WaitAsync(cts.Token);
        // Past the commit interval, two more batches make the loop run its periodic commit
        // check between them with completed, uncommitted progress.
        await Task.Delay(10, cts.Token);
        for (int offset = 1; offset <= 2; offset++)
        {
            consumer.Enqueue(CreateResult(partition, offset));
            await processed.WaitAsync(cts.Token);
        }

        // Cancellation can end the batch enumerator quietly between batches, so the run may
        // return normally instead of throwing; either is a clean stop.
        await StopRuntimeAsync(cts, runTask);
        await Assert.That(consumer.CommitAttempts).IsEqualTo(0);
    }

    [Test]
    [Arguments(ErrorCode.FencedMemberEpoch)]
    [Arguments(ErrorCode.UnknownMemberId)]
    [Arguments(ErrorCode.StaleMemberEpoch)]
    public async Task RunPartitionedAsync_PeriodicCommitRejectedByMembershipLoss_KeepsRunningAndRetries(ErrorCode errorCode)
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        consumer.CommitFailures.Enqueue(new GroupException(errorCode, "fenced"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(20)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));

        // The rejected commit changed nothing, so the next interval commits the same offset.
        await Assert.That(() => consumer.CommitCalls.SelectMany(static offsets => offsets).ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new[] { new TopicPartitionOffset("topic-a", 0, 1) }), TimeSpan.FromSeconds(5));
        await Assert.That(consumer.CommitAttempts).IsEqualTo(2);
        await Assert.That(runTask.IsCompleted).IsFalse();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_PeriodicCommitFailsForOtherReason_FaultsRun()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        consumer.CommitFailures.Enqueue(new GroupException(ErrorCode.GroupAuthorizationFailed, "denied"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(20)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () => await runTask.WaitAsync(cts.Token).ConfigureAwait(false));
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
    }

    [Test]
    public async Task RunPartitionedAsync_PeriodicCommit_SkipsUnchangedOffsets()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            static (_, _, _) => ValueTask.CompletedTask,
            new PartitionedProcessingOptions
            {
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                CommitInterval = TimeSpan.FromMilliseconds(20)
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await Assert.That(() => consumer.CommitAttempts).Eventually(attempts => attempts.IsEqualTo(1), TimeSpan.FromSeconds(5));

        // Many intervals pass with no new completion; none of them commits again.
        await Task.Delay(250, cts.Token).ConfigureAwait(false);
        await Assert.That(consumer.CommitAttempts).IsEqualTo(1);

        consumer.Enqueue(CreateResult(partition, 1));
        await Assert.That(() => consumer.CommitCalls.SelectMany(static offsets => offsets).ToArray())
            .Eventually(offsets => offsets.IsEquivalentTo(new[]
            {
                new TopicPartitionOffset("topic-a", 0, 1),
                new TopicPartitionOffset("topic-a", 0, 2)
            }), TimeSpan.FromSeconds(5));

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task CommitProcessedAsync_UnchangedOffsetAfterFence_StillReachesTheConsumer()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        var secondCommit = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    context.MarkProcessed(message);
                    await context.CommitProcessedAsync(cancellationToken).ConfigureAwait(false);

                    // The offset is already committed; the membership is fenced before the repeat.
                    consumer.CommitFailures.Enqueue(new GroupException(ErrorCode.FencedMemberEpoch, "fenced"));
                    try
                    {
                        await context.CommitProcessedAsync(cancellationToken).ConfigureAwait(false);
                        secondCommit.TrySetResult(null);
                    }
                    catch (GroupException exception)
                    {
                        secondCommit.TrySetResult(exception);
                    }
                }
            },
            new PartitionedProcessingOptions { CommitPolicy = PartitionCommitPolicy.UserManaged },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));

        Exception? failure = await secondCommit.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Assert.That(failure).IsNotNull();
        await Assert.That(((GroupException)failure!).ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(consumer.CommitAttempts).IsEqualTo(2);

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    [Test]
    public async Task RunPartitionedAsync_RevokeCommitRejectedByMembershipLoss_KeepsRunning()
    {
        var partition = new TopicPartition("topic-a", 0);
        var consumer = new TestConsumer();
        consumer.SetAssignment(partition);
        consumer.CommitFailures.Enqueue(new GroupException(ErrorCode.FencedMemberEpoch, "fenced"));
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
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
            },
            cts.Token).AsTask();

        consumer.Enqueue(CreateResult(partition, 0));
        await processed.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        await consumer.RevokeFromCoordinatorAsync(partition).ConfigureAwait(false);

        await Assert.That(() => consumer.CommitAttempts).Eventually(attempts => attempts.IsEqualTo(1), TimeSpan.FromSeconds(5));
        await Task.Delay(100, cts.Token).ConfigureAwait(false);
        await Assert.That(runTask.IsCompleted).IsFalse();
        await Assert.That(consumer.CommitCalls).IsEmpty();

        await StopRuntimeAsync(cts, runTask).ConfigureAwait(false);
    }

    private static async ValueTask StopRuntimeAsync(
        CancellationTokenSource cancellationTokenSource,
        Task runTask)
    {
        await cancellationTokenSource.CancelAsync().ConfigureAwait(false);

        try
        {
            await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static TaskCompletionSource NewCompletionSource()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static long[] Snapshot(
        ConcurrentDictionary<TopicPartition, List<long>> processed,
        TopicPartition partition)
    {
        if (!processed.TryGetValue(partition, out List<long>? offsets))
        {
            return [];
        }

        lock (offsets)
        {
            return offsets.ToArray();
        }
    }

    private static long[] Snapshot(
        ConcurrentDictionary<string, List<long>> processed,
        string key)
    {
        if (!processed.TryGetValue(key, out List<long>? offsets))
        {
            return [];
        }

        lock (offsets)
        {
            return offsets.ToArray();
        }
    }

    private static PartitionLane<string, string> CreateLane(
        TopicPartition partition,
        int capacity,
        Action<PartitionLane<string, string>> capacityAvailable)
    {
        return new PartitionLane<string, string>(
            partition,
            capacity,
            static (_, _) => ValueTask.CompletedTask,
            capacityAvailable,
            static (_, exception) => throw new InvalidOperationException("Lane failed.", exception));
    }

    private static async Task ReadLaneMessagesAsync(
        PartitionLane<string, string> lane,
        int count,
        CancellationToken cancellationToken)
    {
        await using IAsyncEnumerator<ConsumeResult<string, string>> enumerator = lane.Messages.GetAsyncEnumerator(cancellationToken);
        for (int i = 0; i < count; i++)
        {
            bool hasMessage = await enumerator.MoveNextAsync().ConfigureAwait(false);
            await Assert.That(hasMessage).IsTrue();
        }
    }

    private static ConsumeResult<string, string> CreateResult(
        TopicPartition partition,
        long offset,
        int? leaderEpoch = null,
        string? key = null)
    {
        ReadOnlyMemory<byte> keyData = key is null
            ? ReadOnlyMemory<byte>.Empty
            : System.Text.Encoding.UTF8.GetBytes(key);

        return new ConsumeResult<string, string>(
            topic: partition.Topic,
            partition: partition.Partition,
            offset: offset,
            keyData: keyData,
            isKeyNull: key is null,
            valueData: default,
            isValueNull: true,
            headers: null,
            timestampMs: 0,
            timestampType: TimestampType.NotAvailable,
            leaderEpoch: leaderEpoch,
            keyDeserializer: Serializers.String,
            valueDeserializer: null);
    }

    internal class TestConsumer :
        IKafkaConsumer<string, string>,
        IConsumerPositions,
        IConsumerPartitions,
        IConsumerOffsets,
        IConsumerRebalanceEventSource,
        IConsumerLoggerFactorySource,
        IConsumerCommitConfiguration
    {
        private readonly object _gate = new();
        private readonly Queue<ConsumeResult<string, string>> _records = [];
        // Every record enqueued, so Seek can redeliver records a batch already handed out.
        private readonly List<ConsumeResult<string, string>> _log = [];
        private readonly HashSet<TopicPartition> _assignment = [];
        private readonly HashSet<TopicPartition> _paused = [];
        private readonly HashSet<string> _subscription = new(StringComparer.Ordinal);
        private readonly List<IRebalanceListener> _rebalanceListeners = [];
        private readonly SemaphoreSlim _changed = new(0);
        private int _consumeOneCalls;
        private int _consumeBatchCalls;
        private int _assignmentReads;
        private int _commitAttempts;

        public IReadOnlySet<string> Subscription => _subscription;

        public string? SubscriptionPattern => null;

        public IReadOnlySet<TopicPartition> Assignment
        {
            get
            {
                Interlocked.Increment(ref _assignmentReads);
                lock (_gate)
                {
                    return _assignment.ToHashSet();
                }
            }
        }

        public int AssignmentReads => Volatile.Read(ref _assignmentReads);

        /// <summary>
        /// Mirrors KafkaConsumer.ConsumeBatchAsync: a batch the caller resumes past without
        /// enumerating stays at the head of the queue and is yielded again immediately.
        /// </summary>
        public bool RedeliverUnenumeratedBatches
        {
            get; init;
        }

        public IReadOnlySet<TopicPartition> Paused
        {
            get
            {
                lock (_gate)
                {
                    return _paused.ToHashSet();
                }
            }
        }

        public string? MemberId => "member-a";

        public bool IsLeavingGroup
        {
            get; set;
        }

        public ConsumerGroupMetadata? ConsumerGroupMetadata => new()
        {
            GroupId = "group-a",
            GenerationId = 1,
            MemberId = "member-a"
        };

        public IConsumerPositions Positions => this;

        public IConsumerPartitions Partitions => this;

        public IConsumerOffsets Offsets => this;

        public List<TopicPartition[]> PauseCalls
        {
            get;
        } = [];

        public List<TopicPartition[]> ResumeCalls
        {
            get;
        } = [];

        public List<TopicPartitionOffset[]> CommitCalls
        {
            get;
        } = [];

        /// <summary>The offset <see cref="GetCommittedOffsetAsync"/> reports for every partition.</summary>
        public long? CommittedOffset
        {
            get; set;
        }

        /// <summary>Failures thrown, one per call, by the next offset commits.</summary>
        public ConcurrentQueue<Exception> CommitFailures
        {
            get;
        } = new();

        public int CommitAttempts => Volatile.Read(ref _commitAttempts);

        public List<TopicPartitionOffset> StoredOffsets
        {
            get;
        } = [];

        public int ConsumeOneCalls => Volatile.Read(ref _consumeOneCalls);

        public int ConsumeBatchCalls => Volatile.Read(ref _consumeBatchCalls);

        public TaskCompletionSource? CommitStarted
        {
            get; init;
        }

        public TaskCompletionSource? ReleaseCommit
        {
            get; init;
        }

        public Action? CommitStartedCallback
        {
            get; init;
        }

        public ILoggerFactory? LoggerFactory
        {
            get; init;
        }

        public OffsetCommitMode OffsetCommitMode
        {
            get; init;
        } = OffsetCommitMode.Manual;

        public bool EnableAutoOffsetStore
        {
            get; init;
        } = true;

        public bool HasConsumerGroup
        {
            get; init;
        } = true;

        IReadOnlySet<TopicPartition> IConsumerPartitions.Assignment => Assignment;

        IReadOnlySet<TopicPartition> IConsumerPartitions.Paused => Paused;

        IDisposable IConsumerRebalanceEventSource.RegisterRuntimeRebalanceListener(IRebalanceListener listener)
        {
            lock (_gate)
            {
                _rebalanceListeners.Add(listener);
            }

            return new RebalanceRegistration(this, listener);
        }

        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public void Subscribe(params string[] topics)
        {
            throw new NotSupportedException();
        }

        public void Subscribe(Func<string, bool> topicFilter)
        {
            throw new NotSupportedException();
        }

        public void SubscribePattern(string pattern)
        {
            throw new NotSupportedException();
        }

        public void Unsubscribe()
        {
            throw new NotSupportedException();
        }

        public async IAsyncEnumerable<ConsumeResult<string, string>> ConsumeAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ConsumeResult<string, string>? result = await ConsumeOneAsync(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                if (result.HasValue)
                {
                    yield return result.Value;
                }
            }
        }

        public async ValueTask<ConsumeResult<string, string>?> ConsumeOneAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _consumeOneCalls);

            DateTimeOffset deadline = timeout == Timeout.InfiniteTimeSpan
                ? DateTimeOffset.MaxValue
                : DateTimeOffset.UtcNow.Add(timeout);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (TryDequeueAvailable(out ConsumeResult<string, string> result))
                {
                    return result;
                }

                if (timeout == TimeSpan.Zero)
                {
                    return null;
                }

                if (timeout == Timeout.InfiniteTimeSpan)
                {
                    await _changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return null;
                }

                if (!await _changed.WaitAsync(remaining, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }
            }
        }

        public virtual async IAsyncEnumerable<ConsumeBatch<string, string>> ConsumeBatchAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _consumeBatchCalls);

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!TryDequeueBatch(out List<ConsumeResult<string, string>> results))
                {
                    await _changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                int seeksBeforeBatch;
                lock (_gate)
                {
                    seeksBeforeBatch = SeekCalls.Count;
                }

                using PendingFetchData pending = CreatePendingFetchData(results);
                yield return new ConsumeBatch<string, string>(
                    pending,
                    Serializers.String,
                    Serializers.String,
                    new BatchIterationGuard(
                        null,
                        0,
                        partition => IsAssigned(partition)
                            ? BatchIterationStatus.Continue
                            : BatchIterationStatus.Stopped));

                // Like KafkaConsumer, a seek drops the partition's stale fetched records.
                if (RedeliverUnenumeratedBatches && !pending.IsExhausted && !WasSeekedSince(results, seeksBeforeBatch))
                {
                    RequeueAtFront(results);
                }
            }
        }

        public async IAsyncEnumerable<ConsumeRawBatch> ConsumeRawBatchAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.CompletedTask.ConfigureAwait(false);
            throw new NotSupportedException();
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        public void RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
        {
        }

        public void UnregisterMetricFromSubscription(string name)
        {
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public async ValueTask CommitAsync(
            IEnumerable<TopicPartitionOffset> offsets,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(offsets);
            cancellationToken.ThrowIfCancellationRequested();
            // Mirrors KafkaConsumer, which has no coordinator to commit through without a group.
            if (!HasConsumerGroup)
            {
                throw new InvalidOperationException("Offset commits require a consumer group");
            }

            // Arm cancellation before telling the test it can cancel and release us.
            // WaitAsync on an already-completed release task would ignore cancellation.
            Task? releaseCommit = ReleaseCommit?.Task.WaitAsync(cancellationToken);
            CommitStarted?.TrySetResult();
            CommitStartedCallback?.Invoke();
            if (releaseCommit is not null)
            {
                await releaseCommit.ConfigureAwait(false);
            }

            // CommitStarted can let the test cancel and release before WaitAsync
            // registers. A completed task bypasses WaitAsync's cancellation check;
            // the fake must still observe cancellation before recording a commit.
            cancellationToken.ThrowIfCancellationRequested();

            Interlocked.Increment(ref _commitAttempts);
            if (CommitFailures.TryDequeue(out Exception? failure))
            {
                throw failure;
            }

            lock (_gate)
            {
                CommitCalls.Add(offsets.ToArray());
            }
        }

        public void StoreOffset(ConsumeResult<string, string> result)
        {
        }

        public void StoreOffset(TopicPartitionOffset offset)
        {
            lock (_gate)
            {
                StoredOffsets.Add(offset);
            }
        }

        public ValueTask CloseAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask CloseAsync(
            ConsumerCloseOptions options,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<long?> GetCommittedOffsetAsync(
            TopicPartition partition,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(CommittedOffset);
        }

        public long? GetPosition(TopicPartition partition)
        {
            return null;
        }

        public List<TopicPartitionOffset> SeekCalls
        {
            get;
        } = [];

        /// <summary>
        /// Mirrors KafkaConsumer.Seek: drops the partition's queued records and fetches it again
        /// from <paramref name="offset"/>.
        /// </summary>
        public void Seek(TopicPartitionOffset offset)
        {
            var partition = new TopicPartition(offset.Topic, offset.Partition);
            lock (_gate)
            {
                SeekCalls.Add(offset);
                int count = _records.Count;
                for (int i = 0; i < count; i++)
                {
                    ConsumeResult<string, string> queued = _records.Dequeue();
                    if (queued.Topic != offset.Topic || queued.Partition != offset.Partition)
                    {
                        _records.Enqueue(queued);
                    }
                }

                foreach (ConsumeResult<string, string> logged in _log)
                {
                    if (new TopicPartition(logged.Topic, logged.Partition) == partition && logged.Offset >= offset.Offset)
                    {
                        _records.Enqueue(logged);
                    }
                }
            }

            _changed.Release();
        }

        public void SeekToBeginning(params TopicPartition[] partitions)
        {
        }

        public void SeekToEnd(params TopicPartition[] partitions)
        {
        }

        public void Assign(params TopicPartition[] partitions)
        {
            SetAssignment(partitions);
        }

        public void Unassign()
        {
            SetAssignment();
        }

        public void IncrementalAssign(IEnumerable<TopicPartitionOffset> partitions)
        {
            ArgumentNullException.ThrowIfNull(partitions);

            lock (_gate)
            {
                foreach (TopicPartitionOffset offset in partitions)
                {
                    _assignment.Add(new TopicPartition(offset.Topic, offset.Partition));
                }
            }

            _changed.Release();
        }

        public void IncrementalUnassign(IEnumerable<TopicPartition> partitions)
        {
            ArgumentNullException.ThrowIfNull(partitions);

            lock (_gate)
            {
                foreach (TopicPartition partition in partitions)
                {
                    _assignment.Remove(partition);
                }
            }

            _changed.Release();
        }

        public void Pause(params TopicPartition[] partitions)
        {
            ArgumentNullException.ThrowIfNull(partitions);

            lock (_gate)
            {
                PauseCalls.Add(partitions.ToArray());
                foreach (TopicPartition partition in partitions)
                {
                    _paused.Add(partition);
                }
            }

            PausedCallback?.Invoke(partitions);
            _changed.Release();
        }

        /// <summary>Runs after each Pause call records its partitions.</summary>
        public Action<TopicPartition[]>? PausedCallback
        {
            get; init;
        }

        public void Resume(params TopicPartition[] partitions)
        {
            ArgumentNullException.ThrowIfNull(partitions);

            lock (_gate)
            {
                ResumeCalls.Add(partitions.ToArray());
                foreach (TopicPartition partition in partitions)
                {
                    _paused.Remove(partition);
                }
            }

            _changed.Release();
        }

        /// <summary>
        /// Resolves offsets-for-times lookups. A null result leaves the partition out, and no
        /// partition resolves when unset.
        /// </summary>
        public Func<TopicPartitionTimestamp, long?>? OffsetForTime
        {
            get; init;
        }

        public ValueTask<IReadOnlyDictionary<TopicPartition, long>> GetOffsetsForTimesAsync(
            IEnumerable<TopicPartitionTimestamp> timestampsToSearch,
            CancellationToken cancellationToken = default)
        {
            var offsets = new Dictionary<TopicPartition, long>();
            if (OffsetForTime is { } offsetForTime)
            {
                foreach (TopicPartitionTimestamp timestamp in timestampsToSearch)
                {
                    if (offsetForTime(timestamp) is { } offset)
                    {
                        offsets[timestamp.TopicPartition] = offset;
                    }
                }
            }

            return ValueTask.FromResult<IReadOnlyDictionary<TopicPartition, long>>(offsets);
        }

        public WatermarkOffsets? GetWatermarkOffsets(TopicPartition topicPartition)
        {
            return null;
        }

        public ValueTask<WatermarkOffsets> QueryWatermarkOffsetsAsync(
            TopicPartition topicPartition,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(new WatermarkOffsets(0, 0));
        }

        public void SetAssignment(params TopicPartition[] partitions)
        {
            lock (_gate)
            {
                _assignment.Clear();
                _paused.RemoveWhere(partition => !partitions.Contains(partition));
                foreach (TopicPartition partition in partitions)
                {
                    _assignment.Add(partition);
                }
            }

            _changed.Release();
        }

        /// <summary>
        /// Fires OnPartitionsAssigned without publishing the assignment, as KafkaConsumer does
        /// until its consume loop next synchronizes. Fetching starts only after publication.
        /// </summary>
        public void FireAssignedBeforePublication(params TopicPartition[] partitions)
        {
            FireRebalanceListener(listener => listener.OnPartitionsAssignedAsync(partitions, CancellationToken.None));
        }

        /// <summary>
        /// Fires OnPartitionsRevoked while the published assignment still holds the partitions.
        /// Completes when the listeners return, as the coordinator awaits them.
        /// </summary>
        public Task FireRevokedBeforePublicationAsync(params TopicPartition[] partitions)
        {
            return FireRebalanceListenerAsync(listener => listener.OnPartitionsRevokedAsync(partitions, CancellationToken.None));
        }

        /// <summary>Publishes an assignment and queues records for it in one step, without a callback.</summary>
        public void SetAssignmentAndEnqueue(
            TopicPartition[] partitions,
            params ConsumeResult<string, string>[] results)
        {
            lock (_gate)
            {
                _assignment.Clear();
                foreach (TopicPartition partition in partitions)
                {
                    _assignment.Add(partition);
                }

                foreach (ConsumeResult<string, string> result in results)
                {
                    _records.Enqueue(result);
                    _log.Add(result);
                }
            }

            _changed.Release(results.Length + 1);
        }

        public void AssignFromCoordinator(params TopicPartition[] partitions)
        {
            SetAssignment(partitions);
            FireRebalanceListener(listener => listener.OnPartitionsAssignedAsync(partitions, CancellationToken.None));
        }

        /// <summary>Revokes the partitions; completes when the listeners return, as the coordinator awaits them.</summary>
        public Task RevokeFromCoordinatorAsync(params TopicPartition[] partitions)
        {
            return RevokeFromCoordinatorAsync(CancellationToken.None, partitions);
        }

        public Task RevokeFromCoordinatorAsync(CancellationToken callbackCancellation, params TopicPartition[] partitions)
        {
            RemoveAssignment(partitions);
            return FireRebalanceListenerAsync(listener => listener.OnPartitionsRevokedAsync(partitions, callbackCancellation));
        }

        public void LoseFromCoordinator(params TopicPartition[] partitions)
        {
            RemoveAssignment(partitions);
            FireRebalanceListener(listener => listener.OnPartitionsLostAsync(partitions, CancellationToken.None));
        }

        public void Enqueue(params ConsumeResult<string, string>[] results)
        {
            lock (_gate)
            {
                foreach (ConsumeResult<string, string> result in results)
                {
                    _records.Enqueue(result);
                    _log.Add(result);
                }
            }

            _changed.Release(results.Length);
        }

        private bool TryDequeueAvailable(out ConsumeResult<string, string> result)
        {
            lock (_gate)
            {
                int count = _records.Count;
                for (int i = 0; i < count; i++)
                {
                    ConsumeResult<string, string> candidate = _records.Dequeue();
                    var partition = new TopicPartition(candidate.Topic, candidate.Partition);
                    if (_assignment.Contains(partition) && !_paused.Contains(partition))
                    {
                        result = candidate;
                        return true;
                    }

                    _records.Enqueue(candidate);
                }
            }

            result = default;
            return false;
        }

        private bool TryDequeueBatch(out List<ConsumeResult<string, string>> results)
        {
            lock (_gate)
            {
                int count = _records.Count;
                TopicPartition batchPartition = default;
                bool hasBatchPartition = false;
                results = [];

                for (int i = 0; i < count; i++)
                {
                    ConsumeResult<string, string> candidate = _records.Dequeue();
                    var partition = new TopicPartition(candidate.Topic, candidate.Partition);
                    if (_assignment.Contains(partition)
                        && !_paused.Contains(partition)
                        && (!hasBatchPartition || partition == batchPartition))
                    {
                        if (!hasBatchPartition)
                        {
                            batchPartition = partition;
                            hasBatchPartition = true;
                        }

                        results.Add(candidate);
                        continue;
                    }

                    _records.Enqueue(candidate);
                }

                return results.Count != 0;
            }
        }

        private bool WasSeekedSince(List<ConsumeResult<string, string>> results, int seekIndex)
        {
            if (results.Count == 0)
            {
                return false;
            }

            // A batch holds one partition.
            var partition = new TopicPartition(results[0].Topic, results[0].Partition);
            lock (_gate)
            {
                for (int i = seekIndex; i < SeekCalls.Count; i++)
                {
                    if (SeekCalls[i].Topic == partition.Topic && SeekCalls[i].Partition == partition.Partition)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private void RequeueAtFront(List<ConsumeResult<string, string>> results)
        {
            lock (_gate)
            {
                int queued = _records.Count;
                foreach (ConsumeResult<string, string> result in results)
                {
                    _records.Enqueue(result);
                }

                for (int i = 0; i < queued; i++)
                {
                    _records.Enqueue(_records.Dequeue());
                }
            }

            _changed.Release();
        }

        private bool IsAssigned(TopicPartition partition)
        {
            lock (_gate)
            {
                return _assignment.Contains(partition);
            }
        }

        private static PendingFetchData CreatePendingFetchData(IReadOnlyList<ConsumeResult<string, string>> results)
        {
            ConsumeResult<string, string> first = results[0];
            long baseOffset = first.Offset;
            long baseTimestamp = first.TimestampMs;
            var records = new Record[results.Count];

            for (int i = 0; i < results.Count; i++)
            {
                ConsumeResult<string, string> result = results[i];
                bool isKeyNull = result.Key is null;
                records[i] = new Record
                {
                    OffsetDelta = checked((int)(result.Offset - baseOffset)),
                    TimestampDelta = result.TimestampMs - baseTimestamp,
                    Key = isKeyNull
                        ? ReadOnlyMemory<byte>.Empty
                        : System.Text.Encoding.UTF8.GetBytes(result.Key!),
                    IsKeyNull = isKeyNull,
                    IsValueNull = true
                };
            }

            var recordBatch = new RecordBatch
            {
                BaseOffset = baseOffset,
                BaseTimestamp = baseTimestamp,
                MaxTimestamp = results[^1].TimestampMs,
                LastOffsetDelta = records[^1].OffsetDelta,
                PartitionLeaderEpoch = first.LeaderEpoch ?? -1,
                Records = records
            };

            var pending = PendingFetchData.Create(
                first.Topic,
                first.Partition,
                new List<RecordBatch> { recordBatch });
            pending.EagerParseAll();
            return pending;
        }

        private void RemoveAssignment(params TopicPartition[] partitions)
        {
            lock (_gate)
            {
                foreach (TopicPartition partition in partitions)
                {
                    _assignment.Remove(partition);
                    _paused.Remove(partition);
                }
            }

            _changed.Release();
        }

        private void RemoveRebalanceListener(IRebalanceListener listener)
        {
            lock (_gate)
            {
                _rebalanceListeners.Remove(listener);
            }
        }

        private void FireRebalanceListener(Func<IRebalanceListener, ValueTask> callback)
        {
            IRebalanceListener[] listeners;
            lock (_gate)
            {
                listeners = _rebalanceListeners.ToArray();
            }

            foreach (IRebalanceListener listener in listeners)
            {
                callback(listener).AsTask().GetAwaiter().GetResult();
            }
        }

        private async Task FireRebalanceListenerAsync(Func<IRebalanceListener, ValueTask> callback)
        {
            IRebalanceListener[] listeners;
            lock (_gate)
            {
                listeners = _rebalanceListeners.ToArray();
            }

            foreach (IRebalanceListener listener in listeners)
            {
                await callback(listener).ConfigureAwait(false);
            }
        }

        private sealed class RebalanceRegistration(
            TestConsumer consumer,
            IRebalanceListener listener) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    consumer.RemoveRebalanceListener(listener);
                }
            }
        }
    }

    private readonly struct StructOffsetList(TopicPartitionOffset[] offsets) : IReadOnlyList<TopicPartitionOffset>
    {
        public int Count => offsets.Length;

        public TopicPartitionOffset this[int index]
        {
            get
            {
                return offsets[index];
            }
        }

        public IEnumerator<TopicPartitionOffset> GetEnumerator()
        {
            return ((IEnumerable<TopicPartitionOffset>)offsets).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return offsets.GetEnumerator();
        }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public ConcurrentQueue<LogEntry> Entries
        {
            get;
        } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return new CapturingLogger(Entries);
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }

    private sealed record LogEntry(LogLevel LogLevel, string Message, Exception? Exception);
}
