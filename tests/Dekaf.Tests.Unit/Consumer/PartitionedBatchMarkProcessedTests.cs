using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class PartitionedBatchMarkProcessedTests
{
    private static readonly TopicPartition s_partition = new("topic-a", 0);

    public enum Path
    {
        Partition,
        PartitionWithWait,
        Key,
        KeyWithWait
    }

    [Test]
    [Arguments(Path.Partition)]
    [Arguments(Path.PartitionWithWait)]
    [Arguments(Path.KeyWithWait)]
    public async Task ParkedHandlerThatGivesUp_KeepsMarkedRecords(Path path)
    {
        PartitionLane<string, string> lane = CreateLane(5);
        TaskCompletionSource parked = NewSignal();
        lane.Start(CreateProcessor(path, async (context, messages, _) =>
        {
            context.MarkProcessed(messages[0]);
            context.MarkProcessed(messages[1]);
            context.MarkProcessed(messages[3]);
            parked.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.StopRequestedToken);
        }));

        await parked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(10))).IsNull();

        TopicPartitionOffset? commit = lane.GetCommitOffset(out long covered);
        await Assert.That(commit!.Value.Offset).IsEqualTo(2);
        await Assert.That(commit.Value.LeaderEpoch).IsEqualTo(1);
        await Assert.That(covered).IsEqualTo(2);
        // The record above the gap completed too, although no commit covers it.
        await Assert.That(lane.UncommittedRecords).IsEqualTo(3);
        await Assert.That(lane.LastProcessedOffset).IsEqualTo(3);
    }

    [Test]
    [Arguments(Path.Partition)]
    [Arguments(Path.PartitionWithWait)]
    [Arguments(Path.KeyWithWait)]
    public async Task CommitInsideHandler_CoversOnlyMarkedRecordsWithoutGap(Path path)
    {
        var commits = new List<long?>();
        TaskCompletionSource handled = NewSignal();
        PartitionLane<string, string> lane = CreateLane(5, lane => commits.Add(lane.GetCommitOffset()?.Offset));
        lane.Start(CreateProcessor(path, async (context, messages, token) =>
        {
            await context.CommitProcessedAsync(token);
            context.MarkProcessed(messages[2]);
            await context.CommitProcessedAsync(token);
            context.MarkProcessed(messages[0]);
            // Marking twice has no effect.
            context.MarkProcessed(messages[0]);
            await context.CommitProcessedAsync(token);
            context.MarkProcessed(messages[1]);
            await context.CommitProcessedAsync(token);
            handled.TrySetResult();
        }));

        await handled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(10))).IsNull();

        await Assert.That(commits).IsEquivalentTo(new long?[] { null, null, 1, 3 });
        // Returning marks the remaining records and counts no record twice.
        await Assert.That(lane.GetCommitOffset(out long covered)!.Value.Offset).IsEqualTo(5);
        await Assert.That(covered).IsEqualTo(5);
        await Assert.That(lane.UncommittedRecords).IsEqualTo(5);
    }

    [Test]
    public async Task KeyOrdered_MarkPassesRecordsAnotherKeyAlreadyCompleted()
    {
        // Key a owns offsets 0 and 2, key b owns 1. Key b returns before key a marks anything.
        PartitionLane<string, string> lane = CreateLane([Record(0, "a"), Record(1, "b"), Record(2, "a")]);
        TaskCompletionSource secondKeyDone = NewSignal();
        TaskCompletionSource release = NewSignal();
        lane.Start(CreateProcessor(Path.Key, async (context, messages, token) =>
        {
            if (messages[0].Key == "b")
            {
                secondKeyDone.TrySetResult();
                return;
            }

            await secondKeyDone.Task.WaitAsync(token);
            // Key b's completion is published only once the coordinator observed it.
            while (context.LastProcessedOffset != 1)
            {
                await Task.Delay(1, token);
            }

            context.MarkProcessed(messages[0]);
            await release.Task.WaitAsync(token);
        }));

        // Key a's handler is still running.
        await Assert.That(() => lane.GetCommitOffset()?.Offset)
            .Eventually(offset => offset.IsEqualTo(2), TimeSpan.FromSeconds(5));
        release.TrySetResult();
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(10))).IsNull();
        await Assert.That(lane.GetCommitOffset(out long covered)!.Value.Offset).IsEqualTo(3);
        await Assert.That(covered).IsEqualTo(3);
    }

    [Test]
    public async Task KeyOrdered_MarkAdvancesCommitWhileInputStaysBusy()
    {
        const int LastOffset = 20;
        // Key a marks its record and keeps running. Each key b handler returns synchronously after
        // queueing the next record, so the dispatcher never runs out of input to read.
        PartitionLane<string, string> lane = CreateLane([Record(0, "a"), Record(1, "b")]);
        TaskCompletionSource<long?> commitWhileBusy = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = NewSignal();
        lane.Start(CreateProcessor(Path.Key, (context, messages, token) =>
        {
            long offset = messages[0].Offset;
            if (offset == 0)
            {
                context.MarkProcessed(messages[0]);
                return new ValueTask(release.Task.WaitAsync(token));
            }

            if (offset == LastOffset)
            {
                commitWhileBusy.TrySetResult(lane.GetCommitOffset()?.Offset);
            }
            else if (!lane.TryEnqueueForTest(Record(offset + 1, "b")))
            {
                throw new InvalidOperationException("The record did not fit.");
            }

            return default;
        }));

        long? commit = await commitWhileBusy.Task.WaitAsync(TimeSpan.FromSeconds(10));
        release.TrySetResult();
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(10))).IsNull();
        // Every record before the last one had completed.
        await Assert.That(commit).IsEqualTo(LastOffset);
        await Assert.That(lane.GetCommitOffset()!.Value.Offset).IsEqualTo(LastOffset + 1);
    }

    [Test]
    public async Task KeyOrdered_FailedHandlerKeepsMarksForReplay()
    {
        // Key a fails after marking 0 but not 2, key b completes 1 and 3, and key c waits for more records.
        PartitionLane<string, string> lane = CreateLane(
            [Record(0, "a"), Record(1, "b"), Record(2, "a"), Record(3, "b"), Record(4, "c")]);
        TaskCompletionSource otherKeyStarted = NewSignal();
        TaskCompletionSource failed = NewSignal();
        PartitionProcessor<string, string> processor = CreateProcessor(Path.KeyWithWait, async (context, messages, _) =>
        {
            if (messages[0].Key == "b")
            {
                otherKeyStarted.TrySetResult();
                await failed.Task;
                return;
            }

            await otherKeyStarted.Task;
            context.MarkProcessed(messages[0]);
            failed.TrySetResult();
            throw new InvalidOperationException("handler failed");
        }, batchSize: 2, PartitionWorkerErrorPolicy.Ignore);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await processor(new PartitionProcessorContext<string, string>(lane), CancellationToken.None));

        // The commit stops in front of record 2, which failed. Only record 4 replays.
        await Assert.That(lane.GetCommitOffset(out long covered)!.Value.Offset).IsEqualTo(2);
        await Assert.That(covered).IsEqualTo(2);
        await Assert.That(lane.Replay!.Gaps.Peek().Start.Offset).IsEqualTo(4);
        await Assert.That(lane.UncommittedRecords).IsEqualTo(3);
    }

    [Test]
    [Arguments(Path.Partition)]
    [Arguments(Path.PartitionWithWait)]
    public async Task PartitionEofInsideBatch_DoesNotBlockMarks(Path path)
    {
        PartitionLane<string, string> lane = CreateLane(
            [Record(0, null), ConsumeResult<string, string>.CreatePartitionEof("topic-a", 0, 1), Record(1, null), Record(2, null)]);
        TaskCompletionSource parked = NewSignal();
        lane.Start(CreateProcessor(path, async (context, messages, _) =>
        {
            context.MarkProcessed(messages[2]);
            context.MarkProcessed(messages[1]);
            context.MarkProcessed(messages[0]);
            parked.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.StopRequestedToken);
        }, batchSize: 4));

        await parked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(10))).IsNull();
        await Assert.That(lane.GetCommitOffset(out long covered)!.Value.Offset).IsEqualTo(2);
        await Assert.That(covered).IsEqualTo(2);
        await Assert.That(lane.UncommittedRecords).IsEqualTo(2);
    }

    [Test]
    [Arguments(Path.Partition)]
    [Arguments(Path.Key)]
    public async Task ForeignRecord_Throws(Path path)
    {
        PartitionLane<string, string> lane = CreateLane(5);
        var errors = new List<Exception>();
        TaskCompletionSource parked = NewSignal();
        lane.Start(CreateProcessor(path, async (context, messages, _) =>
        {
            foreach (ConsumeResult<string, string> foreign in new[]
            {
                Record(0, "a", new TopicPartition("topic-a", 1)),
                Record(0, "a", new TopicPartition("topic-b", 0)),
                WithFetchGeneration(messages[0], 7)
            })
            {
                try
                {
                    context.MarkProcessed(foreign);
                }
                catch (InvalidOperationException error)
                {
                    errors.Add(error);
                }
            }

            parked.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.StopRequestedToken);
        }));

        await parked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(10))).IsNull();
        await Assert.That(errors.Count).IsEqualTo(3);
        await Assert.That(lane.GetCommitOffset()).IsNull();
    }

    [Test]
    [Arguments(Path.Partition)]
    [Arguments(Path.KeyWithWait)]
    public async Task LateOrUnrelatedMark_DoesNotAffectNextBatch(Path path)
    {
        // The handler storage and context are reused for the second batch.
        PartitionLane<string, string> lane = CreateLane(10);
        ConsumeResult<string, string> previous = default;
        PartitionBatchProcessorContext<string, string>? used = null;
        ConsumeResult<string, string> givenUp = default;
        TaskCompletionSource parked = NewSignal();
        lane.Start(CreateProcessor(path, async (context, messages, _) =>
        {
            if (messages[0].Offset == 0)
            {
                previous = messages[0];
                context.MarkProcessed(messages[0]);
                return;
            }

            used = context;
            givenUp = messages[0];
            context.MarkProcessed(previous);
            context.MarkProcessed(Record(100, "a"));
            parked.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.StopRequestedToken);
        }));

        await parked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(await lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(10))).IsNull();
        await Assert.That(lane.GetCommitOffset()!.Value.Offset).IsEqualTo(5);

        used!.MarkProcessed(givenUp);
        await Assert.That(lane.GetCommitOffset()!.Value.Offset).IsEqualTo(5);
        await Assert.That(lane.LastProcessedOffset).IsEqualTo(4);
    }

    [Test]
    public async Task ConcurrentMarksAcrossKeys_CommitEveryRecordOnce()
    {
        const int Count = 4000;
        var records = new ConsumeResult<string, string>[Count];
        for (int offset = 0; offset < Count; offset++)
        {
            // Leave offset gaps, as compaction does.
            records[offset] = Record(offset * 2, $"key-{offset % 7}");
        }

        PartitionLane<string, string> lane = CreateLane(records);
        lane.Start(CreateProcessor(Path.Key, async (context, messages, token) =>
        {
            await Task.Yield();
            long before = context.LastProcessedOffset ?? -1;
            Parallel.For(0, messages.Count, index => context.MarkProcessed(messages[index]));
            if (context.LastProcessedOffset < before)
            {
                throw new InvalidOperationException("The highest processed offset moved back.");
            }
        }));

        long last = -1;
        Task<Exception?> stop = lane.StopAsync(PartitionStopPolicy.Drain, TimeSpan.FromSeconds(30)).AsTask();
        while (!stop.IsCompleted)
        {
            if (lane.GetCommitOffset(out long covered) is { } commit)
            {
                // A commit never covers more or fewer records than its offset says.
                await Assert.That(commit.Offset).IsEqualTo((covered - 1) * 2 + 1);
                await Assert.That(commit.Offset).IsGreaterThanOrEqualTo(last);
                last = commit.Offset;
            }

            await Task.Yield();
        }

        await Assert.That(await stop).IsNull();
        await Assert.That(lane.GetCommitOffset(out long total)!.Value.Offset).IsEqualTo((Count - 1) * 2 + 1);
        await Assert.That(total).IsEqualTo(Count);
        await Assert.That(lane.UncommittedRecords).IsEqualTo(Count);
    }

    private static PartitionProcessor<string, string> CreateProcessor(Path path,
        PartitionBatchProcessor<string, string> handler,
        int batchSize = 5,
        PartitionWorkerErrorPolicy errorPolicy = PartitionWorkerErrorPolicy.StopConsumer)
    {
        return PartitionedConsumerExtensions.CreateBatchProcessor(handler, new PartitionedProcessingOptions
        {
            Ordering = path is Path.Key or Path.KeyWithWait ? PartitionedProcessingOrder.Key : PartitionedProcessingOrder.Partition,
            MaxConcurrentHandlersPerPartition = path is Path.Key or Path.KeyWithWait ? 2 : 1,
            MaxBufferedRecordsPerPartition = 32,
            MaxHandlerBatchSize = batchSize,
            // A wait this long means that only full batches start before the lane stops.
            MaxHandlerBatchWait = path is Path.PartitionWithWait or Path.KeyWithWait ? TimeSpan.FromMinutes(1) : TimeSpan.Zero,
            ErrorPolicy = errorPolicy
        }, null);
    }

    private static PartitionLane<string, string> CreateLane(int count, Action<PartitionLane<string, string>>? onCommit = null)
    {
        return CreateLane(Enumerable.Range(0, count).Select(static offset => Record(offset, "a")).ToArray(), onCommit);
    }

    // Records are queued before the processor starts, so the batches are deterministic.
    private static PartitionLane<string, string> CreateLane(ConsumeResult<string, string>[] records,
        Action<PartitionLane<string, string>>? onCommit = null)
    {
        var lane = new PartitionLane<string, string>(s_partition, records.Length, (lane, _) =>
        {
            onCommit?.Invoke(lane);
            return default;
        }, static _ =>
        {
        }, static (_, _) =>
        {
        });
        foreach (ConsumeResult<string, string> record in records)
        {
            if (!lane.TryEnqueueForTest(record))
            {
                throw new InvalidOperationException("The record did not fit.");
            }
        }

        return lane;
    }

    private static ConsumeResult<string, string> Record(long offset, string? key, TopicPartition? partition = null)
    {
        TopicPartition source = partition ?? s_partition;
        return new ConsumeResult<string, string>(source.Topic, source.Partition, offset,
            key is null ? default : System.Text.Encoding.UTF8.GetBytes(key), key is null,
            default, true, null, 0, TimestampType.CreateTime, checked((int)offset), Serializers.String, null);
    }

    private static ConsumeResult<string, string> WithFetchGeneration(ConsumeResult<string, string> record, int generation)
    {
        object boxed = record;
        typeof(ConsumeResult<string, string>)
            .GetField("_fetchGeneration", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(boxed, generation);
        return (ConsumeResult<string, string>)boxed;
    }

    private static TaskCompletionSource NewSignal()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
