using System.Threading.Tasks.Sources;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class PartitionedDispatchCoordinatorTests
{
    [Test]
    public async Task CustomScalarComparer_SerializesEqualKeysWhileDifferentKeysProgress()
    {
        PartitionLane<int, int> lane = CreateLane(3);
        await Assert.That(lane.TryEnqueueForTest(CreateRecord(0, keyOverride: 10))).IsTrue();
        await Assert.That(lane.TryEnqueueForTest(CreateRecord(1, keyOverride: 20))).IsTrue();
        await Assert.That(lane.TryEnqueueForTest(CreateRecord(2, keyOverride: 11))).IsTrue();
        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var equalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var differentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, 2, 3,
            (records, _) =>
            {
                if (records[0].Offset == 0)
                {
                    return new ValueTask(releaseFirst.Task);
                }

                if (records[0].Offset == 1)
                {
                    equalStarted.TrySetResult();
                }
                else
                {
                    differentStarted.TrySetResult();
                }

                return default;
            }, new KeyOrderedStorageTests.ModuloTenComparer());
        Task processing = dispatcher.RunAsync(timeout.Token).AsTask();
        try
        {
            await differentStarted.Task.WaitAsync(timeout.Token);
            await Assert.That(equalStarted.Task.IsCompleted).IsFalse();
        }
        finally
        {
            releaseFirst.TrySetResult();
            await processing.WaitAsync(timeout.Token);
        }

        await Assert.That(equalStarted.Task.IsCompletedSuccessfully).IsTrue();
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    public async Task AutomaticCompletion_RetiresQueuedReservationsAndSkipsFutureStorage()
    {
        PartitionLane<int, int> lane = CreateLane(4);
        OffsetCompletionBatch publishing = lane.CreateCompletionBatch(4)!;
        await Assert.That(lane.TryEnqueue(CreateRecord(0), publishing)).IsTrue();
        OffsetCompletionBatch finished = lane.CreateCompletionBatch(1)!;
        await Assert.That(lane.TryEnqueue(CreateRecord(1), finished)).IsTrue();
        lane.EndBatch(finished, 1);

        lane.EnableAutomaticCompletion();
        await Assert.That(finished.Nodes).IsNull();
        await Assert.That(publishing.Nodes).IsNotNull();
        // The writer can still publish from the batch that raced processor startup.
        await Assert.That(lane.TryEnqueue(CreateRecord(2), publishing)).IsTrue();
        lane.EndBatch(publishing, 2);
        await Assert.That(publishing.Nodes).IsNull();
        OffsetCompletionBatch? automatic = lane.CreateCompletionBatch(4);
        await Assert.That(automatic).IsNull();
        await Assert.That(lane.TryEnqueue(CreateRecord(3), automatic)).IsTrue();
        lane.EndBatch(automatic, 1);
        for (int offset = 0; offset < 4; offset++)
        {
            await Assert.That(lane.TryReadMessage(out ConsumeResult<int, int> record)).IsTrue();
            await Assert.That(record.Offset).IsEqualTo(offset);
            record.ReleaseStorage();
        }
    }

    [Test]
    [Arguments(256, 4, 100, 64)]
    [Arguments(400, 4, 100, 100)]
    [Arguments(8, 3, 4, 2)]
    [Arguments(8, 16, 10, 1)]
    public async Task ConfiguredBatchBudget_AppliesDocumentedKeyOrderedCap(
        int bufferedRecords, int concurrency, int requestedBatchSize, int expectedBatchSize)
    {
        int count = bufferedRecords + 1;
        PartitionLane<int, int> lane = CreateLane(count);
        for (int offset = 0; offset < count; offset++)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateRecord(offset, keyOverride: 0))).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handled = 0;
        int largestBatch = 0;
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), requestedBatchSize, concurrency, bufferedRecords,
            (records, _) =>
            {
                bool first = handled == 0;
                largestBatch = Math.Max(largestBatch, records.Count);
                foreach (ConsumeResult<int, int> record in records)
                {
                    if (record.Offset != handled++)
                    {
                        throw new InvalidOperationException("Batch budgeting lost or reordered a record.");
                    }
                }
                // Let the coordinator buffer a full window behind the first handler,
                // so the next invocation can reach the documented cap for this key.
                return first ? new ValueTask(releaseFirst.Task) : default;
            }, automaticCompletion: true);
        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        try
        {
            await Assert.That(handled).IsEqualTo(1);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await processing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await Assert.That(handled).IsEqualTo(count);
        await Assert.That(largestBatch).IsEqualTo(expectedBatchSize);
        await Assert.That(lane.GetCommitOffset()).IsEqualTo(new TopicPartitionOffset("dispatch", 0, count, count - 1));
    }

    [Test]
    public async Task GrowingPendingAndBatchStorage_PreservesActiveRecordsAndOrder()
    {
        const int Count = 257;
        PartitionLane<int, int> lane = CreateLane(Count);
        for (int offset = 0; offset < Count; offset++)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateRecord(offset, keyOverride: 0))).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handled = 0;
        int largestBatch = 0;
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 32, 2, Count,
            (records, _) =>
            {
                bool first = handled == 0;
                largestBatch = Math.Max(largestBatch, records.Count);
                foreach (ConsumeResult<int, int> record in records)
                {
                    if (record.Offset != handled++)
                    {
                        throw new InvalidOperationException("Storage growth lost or reordered a record.");
                    }
                }

                return first ? new ValueTask(releaseFirst.Task) : default;
            }, automaticCompletion: true);
        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        try
        {
            await Assert.That(handled).IsEqualTo(1);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await processing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await Assert.That(handled).IsEqualTo(Count);
        await Assert.That(largestBatch).IsEqualTo(32);
        await Assert.That(lane.GetCommitOffset()).IsEqualTo(new TopicPartitionOffset("dispatch", 0, Count, Count - 1));
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task LargeConfiguredLimits_AllocateOnlyForActiveWork(int concurrency)
    {
        PartitionLane<int, int> lane = CreateLane(1);
        await Assert.That(lane.TryEnqueueForTest(CreateRecord(0))).IsTrue();
        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        int handled = 0;
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), int.MaxValue, concurrency, int.MaxValue,
            (records, _) =>
            {
                handled += records.Count;
                return default;
            }, automaticCompletion: true);
        await dispatcher.RunAsync(CancellationToken.None);
        await Assert.That(handled).IsEqualTo(1);
        await Assert.That(lane.GetCommitOffset()).IsEqualTo(new TopicPartitionOffset("dispatch", 0, 1, 0));
    }

    [Test]
    public async Task HandlerFailure_IsObservedWhileInputRemainsAvailable()
    {
        PartitionLane<int, int> lane = CreateLane(8);
        for (int index = 0; index < 8; index++)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateRecord(index))).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        var first = new TaskCompletionSource();
        var failure = new InvalidOperationException("asynchronous handler failed");
        var handled = new List<long>();
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, 2, 2,
            (records, _) =>
            {
                long offset = records[0].Offset;
                handled.Add(offset);
                if (offset == 0)
                {
                    return new ValueTask(first.Task);
                }

                if (offset == 1)
                {
                    first.SetException(failure);
                }

                return default;
            }, automaticCompletion: true);

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await dispatcher.RunAsync(CancellationToken.None));
        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(handled).IsEquivalentTo(new long[] { 0, 1 });
    }

    [Test]
    public async Task PublishedCheckpoint_KeepsOffsetAndEpochFromSameCompletion()
    {
        PartitionLane<int, int> lane = CreateLane(1);
        AutomaticPartitionProgress progress = lane.EnableAutomaticCompletion();
        using var start = new ManualResetEventSlim();
        int finished = 0;
        var writer = Task.Run(() =>
        {
            start.Wait();
            for (int offset = 1; offset <= 100000; offset++)
            {
                progress.Publish(offset, offset, offset);
            }

            Volatile.Write(ref finished, 1);
        });
        var reader = Task.Run(() =>
        {
            start.Set();
            do
            {
                if (lane.GetCommitOffset(out long completedRecords) is { } checkpoint
                    && (checkpoint.Offset != checkpoint.LeaderEpoch || checkpoint.Offset != completedRecords))
                {
                    throw new InvalidOperationException("Checkpoint mixed two publications.");
                }
            } while (Volatile.Read(ref finished) == 0);
        });
        await Task.WhenAll(writer, reader).WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(lane.GetCommitOffset()).IsEqualTo(new TopicPartitionOffset("dispatch", 0, 100000, 100000));
    }

    [Test]
    public async Task ConcurrentCompletions_AreObservedExactlyOnceAcrossReusedWorkers()
    {
        const int Rounds = 64;
        const int Concurrency = 3;
        PartitionLane<int, int> lane = CreateLane(Rounds * Concurrency);
        var releases = new TaskCompletionSource[Rounds * Concurrency];
        var started = new TaskCompletionSource[Rounds];
        for (int index = 0; index < releases.Length; index++)
        {
            releases[index] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Assert.That(lane.TryEnqueueForTest(CreateRecord(index))).IsTrue();
        }

        for (int index = 0; index < started.Length; index++)
        {
            started[index] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);

        int handled = 0;
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, Concurrency, Concurrency,
            (records, _) =>
            {
                int offset = checked((int)records[0].Offset);
                if (++handled % Concurrency == 0)
                {
                    started[handled / Concurrency - 1].TrySetResult();
                }

                return new ValueTask(releases[offset].Task);
            }, automaticCompletion: true);
        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        try
        {
            for (int round = 0; round < Rounds; round++)
            {
                await started[round].Task.WaitAsync(TimeSpan.FromSeconds(10));
                int first = round * Concurrency;
                // Complete in reverse order. Task continuations run independently and
                // publish to the shared stack while the coordinator can drain it.
                for (int index = Concurrency - 1; index >= 0; index--)
                {
                    releases[first + index].TrySetResult();
                }
            }
        }
        finally
        {
            foreach (TaskCompletionSource release in releases)
            {
                release.TrySetResult();
            }

            await processing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await Assert.That(handled).IsEqualTo(releases.Length);
        await Assert.That(lane.GetCommitOffset()).IsEqualTo(
            new TopicPartitionOffset("dispatch", 0, releases.Length, releases.Length - 1));
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    public async Task StalledFirstRecord_ReusesCompletedSlotsWithoutCommittingPastGap()
    {
        PartitionLane<int, int> lane = CreateLane(8);
        long[] offsets = [10, 12, 20, 21, 30, 31];
        foreach (long offset in offsets)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateRecord(offset))).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);

        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new List<long>();
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, 2, 2,
            (records, _) =>
            {
                handled.Add(records[0].Offset);
                return records[0].Offset == 10 ? new ValueTask(releaseFirst.Task) : default;
            }, automaticCompletion: true);

        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        try
        {
            // Later keys can progress beyond the two-record pending budget while
            // the first key remains stalled, without retaining completed history.
            await Assert.That(handled).IsEquivalentTo(offsets);
            await Assert.That(lane.GetCommitOffset()).IsNull();
            await Assert.That(lane.LastProcessedOffset).IsEqualTo(31);
            await Assert.That(processing.IsCompleted).IsFalse();
        }
        finally
        {
            releaseFirst.TrySetResult();
            await processing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await Assert.That(handled).IsEquivalentTo(offsets);
        await Assert.That(lane.GetCommitOffset()).IsEqualTo(new TopicPartitionOffset("dispatch", 0, 32, 31));
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    public async Task HandlerFailure_ObservesOtherHandlerBeforeReleasingItsBatch()
    {
        PartitionLane<int, int> lane = CreateLane(4);
        for (int offset = 0; offset < 4; offset++)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateRecord(offset))).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);

        var failFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("first handler failed");
        var invoked = new List<long>();
        bool secondObserved = false;
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, 2, 4,
            async (records, token) =>
            {
                long offset = records[0].Offset;
                invoked.Add(offset);
                if (offset == 0)
                {
                    await failFirst.Task;
                    throw failure;
                }

                if (offset == 1)
                {
                    using CancellationTokenRegistration registration = token.Register(() => secondCancelled.TrySetResult());
                    await releaseSecond.Task;
                    await Assert.That(records.Count).IsEqualTo(1);
                    await Assert.That(records[0].Offset).IsEqualTo(1);
                    secondObserved = true;
                }
            }, automaticCompletion: true);

        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        try
        {
            failFirst.TrySetResult();
            await secondCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(processing.IsCompleted).IsFalse();
            await Assert.That(invoked).IsEquivalentTo(new long[] { 0, 1 });
        }
        finally
        {
            releaseSecond.TrySetResult();
        }

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await processing.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(secondObserved).IsTrue();
        await Assert.That(lane.GetCommitOffset()).IsNull();
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    public async Task DistinctKeyChurn_RemovesMembershipAndPreservesEveryCheckpoint()
    {
        const int Count = 513;
        PartitionLane<int, int> lane = CreateLane(Count);
        for (int offset = 0; offset < Count; offset++)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateRecord(offset))).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        int handled = 0;
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, 4, 7,
            (records, _) =>
            {
                if (records.Count != 1 || records[0].Offset != handled++)
                {
                    throw new InvalidOperationException("A record was lost or reordered.");
                }

                return default;
            }, automaticCompletion: true);

        ValueTask processing = dispatcher.RunAsync(CancellationToken.None);
        await Assert.That(processing.IsCompletedSuccessfully).IsTrue();
        await processing;
        await Assert.That(handled).IsEqualTo(Count);
        await Assert.That(lane.GetCommitOffset()).IsEqualTo(new TopicPartitionOffset("dispatch", 0, Count, Count - 1));
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task CompletionCleanupFailure_ObservesEveryDetachedWorker(bool multipleFailures, bool changeHash = false)
    {
        var failure = new InvalidOperationException("key cleanup failed");
        ThrowingHashKey[] keys = new[] { new ThrowingHashKey(0), new ThrowingHashKey(1), new ThrowingHashKey(2) };
        var lane = new PartitionLane<ThrowingHashKey, int>(
            new TopicPartition("dispatch", 0), 3,
            static (_, _) => default, static _ =>
            {
            }, static (_, _) =>
            {
            });
        for (int offset = 0; offset < keys.Length; offset++)
        {
            var record = new ConsumeResult<ThrowingHashKey, int>("dispatch", 0, offset,
                keys[offset], offset, null, 0, TimestampType.CreateTime, offset);
            await Assert.That(lane.TryEnqueueForTest(record)).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        var first = new ObservedCompletion();
        var second = new ObservedCompletion();
        var dispatcher = new KeyOrderedPartitionDispatcher<ThrowingHashKey, int>(
            new PartitionProcessorContext<ThrowingHashKey, int>(lane), 1, 3, 3,
            (records, _) =>
            {
                switch (records[0].Offset)
                {
                    case 0:
                        return first.Task;
                    case 1:
                        return second.Task;
                    default:
                        // Both callbacks run inline while the coordinator is inside
                        // this handler. The failing key is first in the detached stack.
                        if (changeHash)
                        {
                            keys[0].HashCode = 100;
                        }
                        else
                        {
                            keys[0].Failure = failure;
                        }

                        if (multipleFailures)
                        {
                            if (changeHash)
                            {
                                keys[1].HashCode = 101;
                            }
                            else
                            {
                                keys[1].Failure = new InvalidOperationException("second key cleanup failed");
                            }
                        }

                        second.Complete();
                        first.Complete();
                        return default;
                }
            }, automaticCompletion: true);

        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await processing.WaitAsync(TimeSpan.FromSeconds(5)));
        if (changeHash)
        {
            await Assert.That(thrown!.Message).IsEqualTo("A partition key changed its hash code or equality while being processed.");
        }
        else
        {
            await Assert.That(thrown).IsSameReferenceAs(failure);
        }

        await Assert.That(first.Observed).IsEqualTo(1);
        await Assert.That(second.Observed).IsEqualTo(1);
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task CancellationDuringReadyDispatch_DoesNotStartQueuedHandlers(int batchSize)
    {
        const int Count = 16;
        PartitionLane<int, int> lane = CreateLane(Count);
        for (int offset = 0; offset < Count; offset++)
        {
            await Assert.That(lane.TryEnqueueForTest(CreateRecord(offset, keyOverride: offset % 4))).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        using var cancellation = new CancellationTokenSource();
        var first = new ObservedCompletion();
        int calls = 0;
        var completed = new List<long>();
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), batchSize, 1, Count,
            (records, _) =>
            {
                calls++;
                foreach (ConsumeResult<int, int> record in records)
                {
                    completed.Add(record.Offset);
                }

                if (calls == 1)
                {
                    return first.Task;
                }
                // Cancel inside a synchronous handler while other keys are already
                // ready. No handler may start after this invocation returns.
                cancellation.Cancel();
                return default;
            }, automaticCompletion: true);

        Task processing = dispatcher.RunAsync(cancellation.Token).AsTask();
        int initiallyStarted = calls;
        int bufferedKeys = dispatcher.LaneCount;
        first.Complete();
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await processing.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.That(initiallyStarted).IsEqualTo(1);
        // Single-record, single-worker dispatch uses one FIFO lane for every key
        // type. Batched dispatch still queues four independent keyed lanes.
        await Assert.That(bufferedKeys).IsEqualTo(batchSize == 1 ? 1 : 4);
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(completed.Count).IsEqualTo(1 + batchSize);
        await Assert.That(first.Observed).IsEqualTo(1);
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
        await Assert.That(lane.GetCommitOffset()).IsEqualTo(new TopicPartitionOffset("dispatch", 0, 2, 1));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Arguments(false, 1)]
    [Arguments(false, 2)]
    public async Task AwaiterSetupFailure_ReleasesWorkerAndPropagatesError(bool failStatus, int callbackMode = 0)
    {
        PartitionLane<int, int> lane = CreateLane(1);
        await Assert.That(lane.TryEnqueueForTest(CreateRecord(0))).IsTrue();
        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        var failure = new InvalidOperationException("awaiter setup failed");
        var source = new ThrowingCompletion(failure, failStatus, callbackMode);
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, 1, 1,
            (_, _) => new ValueTask(source, 0), automaticCompletion: true);
        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await processing.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.That(thrown).IsSameReferenceAs(failure);
        source.CompleteLate();
        await Assert.That(source.Observed).IsEqualTo(callbackMode == 1 ? 1 : 0);
        await Assert.That(lane.GetCommitOffset()).IsNull();
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    public async Task MutatedKeyMatchingAnotherLane_StopsBeforeDispatchingMoreRecords()
    {
        MutableKey[] keys = new[] { new MutableKey(0), new MutableKey(1), new MutableKey(2), new MutableKey(3) };
        var lane = new PartitionLane<MutableKey, int>(new TopicPartition("dispatch", 0), 4,
            static (_, _) => default, static _ =>
            {
            }, static (_, _) =>
            {
            });
        var storage = new TrackedMemory[keys.Length];
        for (int offset = 0; offset < keys.Length; offset++)
        {
            TrackedMemory memory = storage[offset] = new TrackedMemory();
            var batch = new RecordBatch
            {
                BaseOffset = offset,
                LastOffsetDelta = 0,
                Records = [new Record { Key = memory.Memory, Value = memory.Memory }]
            };
            using var pending = PendingFetchData.Create("dispatch", 0, [batch], memoryOwner: memory);
            pending.EagerParseAll();
            ConsumeBatch<MutableKey, int>.Enumerator records = new ConsumeBatch<MutableKey, int>(pending, new MutableKeyDeserializer(keys[offset]), Serializers.Int32).GetEnumerator();
            await Assert.That(records.MoveNext()).IsTrue();
            await Assert.That(lane.TryEnqueueForTest(records.Current)).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        var first = new ObservedCompletion();
        var second = new ObservedCompletion();
        var handled = new List<long>();
        var dispatcher = new KeyOrderedPartitionDispatcher<MutableKey, int>(
            new PartitionProcessorContext<MutableKey, int>(lane), 1, 3, 4,
            (records, _) =>
            {
                long offset = records[0].Offset;
                handled.Add(offset);
                if (offset == 0)
                {
                    return first.Task;
                }

                if (offset == 1)
                {
                    return second.Task;
                }

                if (offset == 2)
                {
                    keys[0].Value = keys[1].Value;
                    first.Complete();
                }

                return default;
            }, automaticCompletion: true);
        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        second.Complete();
        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await processing.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.That(thrown!.Message).IsEqualTo("A partition key changed its hash code or equality while being processed.");
        foreach (TrackedMemory memory in storage)
        {
            await Assert.That(memory.DisposeCount).IsEqualTo(1);
        }

        await Assert.That(handled).IsEquivalentTo(new long[] { 0, 1, 2 });
        await Assert.That(first.Observed).IsEqualTo(1);
        await Assert.That(second.Observed).IsEqualTo(1);
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    public async Task CustomScalarComparerMutation_ReleasesDisplacedLaneAndObservesWorkers()
    {
        (PartitionLane<int, int> lane, TrackedMemory[] storage) = await CreateOwnedInt32LaneAsync(4);
        var first = new ObservedCompletion();
        var second = new ObservedCompletion();
        var comparer = new MutatingInt32Comparer();
        var handled = new List<long>();
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, 3, 4,
            (records, _) =>
            {
                long offset = records[0].Offset;
                handled.Add(offset);
                if (offset == 0)
                {
                    return first.Task;
                }

                if (offset == 1)
                {
                    return second.Task;
                }

                if (offset == 2)
                {
                    comparer.AliasZeroToOne = true;
                    first.Complete();
                }

                return default;
            }, comparer, automaticCompletion: true);
        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        second.Complete();
        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await processing.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.That(thrown!.Message).IsEqualTo("A partition key changed its hash code or equality while being processed.");
        foreach (TrackedMemory memory in storage)
        {
            await Assert.That(memory.DisposeCount).IsEqualTo(1);
        }

        await Assert.That(handled).IsEquivalentTo(new long[] { 0, 1, 2 });
        await Assert.That(first.Observed).IsEqualTo(1);
        await Assert.That(second.Observed).IsEqualTo(1);
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    public async Task CompactPool_ReusedLaneKeepsRecordStorage(
        bool customComparer, CancellationToken cancellationToken)
    {
        (PartitionLane<int, int> lane, TrackedMemory[] storage) = await CreateOwnedInt32LaneAsync(8);
        var first = new ObservedCompletion();
        var second = new ObservedCompletion();
        var handled = new List<long>();
        var dispatcher = new KeyOrderedPartitionDispatcher<int, int>(
            new PartitionProcessorContext<int, int>(lane), 1, 2, 4,
            (records, _) =>
            {
                long offset = records[0].Offset;
                handled.Add(offset);
                return offset switch
                {
                    0 => first.Task,
                    1 => second.Task,
                    _ => default
                };
            }, customComparer ? new MutatingInt32Comparer() : null, automaticCompletion: true);
        Task processing = dispatcher.RunAsync(cancellationToken).AsTask();
        try
        {
            // Both workers are held while the complete pending window owns lanes.
            // The remaining input must reuse those lanes as handlers finish.
            await Assert.That(dispatcher.LaneCount).IsEqualTo(4);
        }
        finally
        {
            first.Complete();
            second.Complete();
            await processing.WaitAsync(cancellationToken);
        }

        await Assert.That(handled).IsEquivalentTo(new long[] { 0, 1, 2, 3, 4, 5, 6, 7 });
        foreach (TrackedMemory memory in storage)
        {
            await Assert.That(memory.DisposeCount).IsEqualTo(1);
        }

        await Assert.That(first.Observed).IsEqualTo(1);
        await Assert.That(second.Observed).IsEqualTo(1);
        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    private static async Task<(PartitionLane<int, int> Lane, TrackedMemory[] Storage)> CreateOwnedInt32LaneAsync(int count)
    {
        PartitionLane<int, int> lane = CreateLane(count);
        var storage = new TrackedMemory[count];
        for (int offset = 0; offset < count; offset++)
        {
            TrackedMemory memory = storage[offset] = new TrackedMemory();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(memory.Bytes, offset);
            var batch = new RecordBatch
            {
                BaseOffset = offset,
                LastOffsetDelta = 0,
                Records = [new Record { Key = memory.Memory, Value = memory.Memory }]
            };
            using var pending = PendingFetchData.Create("dispatch", 0, [batch], memoryOwner: memory);
            pending.EagerParseAll();
            ConsumeBatch<int, int>.Enumerator records = new ConsumeBatch<int, int>(pending, Serializers.Int32, Serializers.Int32).GetEnumerator();
            await Assert.That(records.MoveNext()).IsTrue();
            await Assert.That(lane.TryEnqueueForTest(records.Current)).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        return (lane, storage);
    }

    private sealed class MutatingInt32Comparer : IEqualityComparer<int>
    {
        internal bool AliasZeroToOne
        {
            get; set;
        }
        private int Canonical(int key)
        {
            return AliasZeroToOne && key == 0 ? 1 : key;
        }
        public bool Equals(int x, int y)
        {
            return Canonical(x) == Canonical(y);
        }
        public int GetHashCode(int key)
        {
            return Canonical(key);
        }
    }

    [Test]
    public async Task BinaryHashRebuildFailure_ObservesWorkersAndReleasesEveryOwner()
    {
        const int Count = 9;
        var lane = new PartitionLane<ReadOnlyMemory<byte>, int>(
            new TopicPartition("dispatch", 0), Count,
            static (_, _) => default, static _ =>
            {
            }, static (_, _) =>
            {
            });
        var storage = new TrackedMemory[Count];
        for (int offset = 0; offset < Count; offset++)
        {
            TrackedMemory memory = storage[offset] = new TrackedMemory(1024);
            memory.Bytes[^32] = (byte)offset;
            var batch = new RecordBatch
            {
                BaseOffset = offset,
                LastOffsetDelta = 0,
                Records = [new Record { Key = memory.Memory, Value = memory.Memory[..sizeof(int)] }]
            };
            using var pending = PendingFetchData.Create("dispatch", 0, [batch], memoryOwner: memory);
            pending.EagerParseAll();
            ConsumeBatch<ReadOnlyMemory<byte>, int>.Enumerator records = new ConsumeBatch<ReadOnlyMemory<byte>, int>(pending, Serializers.RawBytes, Serializers.Int32).GetEnumerator();
            await Assert.That(records.MoveNext()).IsTrue();
            await Assert.That(lane.TryEnqueueForTest(records.Current)).IsTrue();
        }

        await lane.StopAsync(PartitionStopPolicy.Drain, Timeout.InfiniteTimeSpan);
        ObservedCompletion[] workers = new[] { new ObservedCompletion(), new ObservedCompletion(), new ObservedCompletion() };
        int started = 0;
        var dispatcher = new KeyOrderedPartitionDispatcher<ReadOnlyMemory<byte>, int>(
            new PartitionProcessorContext<ReadOnlyMemory<byte>, int>(lane), 1, 3, Count,
            (records, _) =>
            {
                int offset = checked((int)records[0].Offset);
                started++;
                // Both keys already own different lanes. Mutation makes the later
                // collision-triggered rebuild encounter duplicate keys after clearing.
                if (offset == 2)
                {
                    storage[0].Bytes[^32] = storage[1].Bytes[^32];
                }

                return workers[offset].Task;
            }, automaticCompletion: true);
        Task processing = dispatcher.RunAsync(CancellationToken.None).AsTask();
        try
        {
            await Assert.That(started).IsEqualTo(3);
            await Assert.That(processing.IsCompleted).IsFalse();
            foreach (TrackedMemory memory in storage)
            {
                await Assert.That(memory.DisposeCount).IsEqualTo(0);
            }
        }
        finally
        {
            foreach (ObservedCompletion worker in workers)
            {
                worker.Complete();
            }
        }

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await processing.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.That(thrown!.InnerException).IsTypeOf<ArgumentException>();
        foreach (TrackedMemory memory in storage)
        {
            await Assert.That(memory.DisposeCount).IsEqualTo(1);
        }

        foreach (ObservedCompletion worker in workers)
        {
            await Assert.That(worker.Observed).IsEqualTo(1);
        }

        await Assert.That(dispatcher.LaneCount).IsEqualTo(0);
    }

    private sealed class TrackedMemory(int length = sizeof(int)) : IPooledMemory
    {
        internal byte[] Bytes
        {
            get;
        } = new byte[length];
        public ReadOnlyMemory<byte> Memory => Bytes;
        internal int DisposeCount
        {
            get; private set;
        }
        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private sealed class MutableKeyDeserializer(MutableKey key) : IDeserializer<MutableKey>
    {
        public MutableKey Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return key;
        }
    }

    private sealed class MutableKey(int value)
    {
        internal int Value
        {
            get; set;
        } = value;
        public override int GetHashCode()
        {
            return Value;
        }
        public override bool Equals(object? obj)
        {
            return obj is MutableKey other && other.Value == Value;
        }
    }

    private sealed class ThrowingCompletion(Exception failure, bool failStatus, int callbackMode) : IValueTaskSource
    {
        private Action<object?>? _continuation;
        private object? _state;
        internal int Observed
        {
            get; private set;
        }
        public void GetResult(short token)
        {
            Observed++;
            throw failure;
        }
        public ValueTaskSourceStatus GetStatus(short token)
        {
            return failStatus ? throw failure : ValueTaskSourceStatus.Pending;
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            if (callbackMode == 1)
            {
                continuation(state);
            }
            else if (callbackMode == 2)
            {
                _continuation = continuation;
                _state = state;
            }

            throw failure;
        }
        internal void CompleteLate()
        {
            _continuation?.Invoke(_state);
        }
    }

    private sealed class ThrowingHashKey(int value)
    {
        internal Exception? Failure
        {
            get; set;
        }
        internal int HashCode
        {
            get; set;
        } = value;
        public override int GetHashCode()
        {
            return Failure is { } failure ? throw failure : HashCode;
        }
        public override bool Equals(object? obj)
        {
            return ReferenceEquals(this, obj);
        }
    }

    private sealed class ObservedCompletion : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source;
        internal int Observed
        {
            get; private set;
        }
        internal ValueTask Task => new(this, _source.Version);
        internal void Complete()
        {
            _source.SetResult(true);
        }
        public void GetResult(short token)
        {
            _source.GetResult(token);
            Observed++;
        }
        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _source.GetStatus(token);
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _source.OnCompleted(continuation, state, token, flags);
        }
    }
    private static PartitionLane<int, int> CreateLane(int capacity)
    {
        return new(
            new TopicPartition("dispatch", 0), capacity,
            static (_, _) => default, static _ =>
            {
            }, static (_, _) =>
            {
            });
    }

    private static ConsumeResult<int, int> CreateRecord(long offset, int? keyOverride = null)
    {
        byte[] key = new byte[sizeof(int)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(key, keyOverride ?? checked((int)offset));
        return new ConsumeResult<int, int>("dispatch", 0, offset, key, false,
            default, true, null, 0, TimestampType.CreateTime, checked((int)offset), Serializers.Int32, null);
    }
}
