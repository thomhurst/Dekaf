using Dekaf.Consumer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class OffsetStoreTimingTests
{
    public enum LastRecordExit
    {
        Break,
        Throw
    }

    [Test]
    [Arguments(2, 5)]
    [Arguments(3, 3)]
    [Timeout(30_000)]
    public async Task Take_LoopCompletes_StagesLastRecordWithoutReadingAnother(
        int count, int available, CancellationToken cancellationToken)
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, available));
        var offsets = new List<long>();

        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellationToken).Take(count))
        {
            offsets.Add(record.Offset);
        }

        await Assert.That(offsets).Count().IsEqualTo(count);
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo((long)count);
        await Assert.That(GetPositions(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo((long)count);
    }

    [Test]
    public async Task Take_AcrossPartitions_StagesEveryRecord()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 2), BufferedFetch(1, 0, 4));

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync().Take(3))
        {
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(2L);
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 1)]).IsEqualTo(1L);
    }

    [Test]
    [MatrixDataSource]
    public async Task Take_LoopLeavesEarly_DoesNotStageThatRecord(
        [Matrix(LastRecordExit.Break, LastRecordExit.Throw)] LastRecordExit exit,
        [Matrix(1L, 2L)] long exitOffset)
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 5));

        await LeaveTakeLoopAsync(consumer, 3, exitOffset, exit);

        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(exitOffset);
    }

    [Test]
    public async Task Take_AfterAnotherOperator_LeavesLastRecordForExplicitCommit()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 5));
        var tp = new TopicPartition(Topic, 0);

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync().Where(static _ => true).Take(3))
        {
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(2L);
        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(3L);
    }

    [Test]
    public async Task Take_SeekOnLastRecord_KeepsSoughtPosition()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 5), BufferedFetch(1, 0, 5));
        var tp = new TopicPartition(Topic, 0);

        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync().Take(3))
        {
            if (record.Offset == 2)
            {
                consumer.Seek(new TopicPartitionOffset(Topic, 0, 1));
            }
        }

        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(1L);
        await Assert.That(GetDirtyStoredOffsets(consumer).GetValueOrDefault(tp)).IsLessThanOrEqualTo(1L);
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(new TopicPartition(Topic, 1))).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Take_PauseThenSeekOtherPartitionOnLastRecord_StagesOnlyProcessedRecord(bool fail)
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(
            BufferedFetch(0, 0, 5), BufferedFetch(1, 0, 5), BufferedFetch(2, 0, 5));
        var tp = new TopicPartition(Topic, 0);

        // The seek applies the pause, which moves the last record's fetch out of the active queue.
        await TakeWithActionOnLastRecordAsync(consumer, fail, () =>
        {
            consumer.Pause(tp);
            consumer.Seek(new TopicPartitionOffset(Topic, 1, 3));
        });

        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(3L);
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(fail ? 2L : 3L);
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(new TopicPartition(Topic, 2))).IsFalse();
    }

    [Test]
    public async Task Take_ResumeThenSeekOtherPartitionOnLastRecord_StagesLastRecord()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(
            BufferedFetch(1, 0, 5), BufferedFetch(0, 0, 5), BufferedFetch(2, 0, 5));
        var resumed = new TopicPartition(Topic, 1);
        consumer.Pause(resumed);

        // The seek applies the resume, which puts the resumed fetch ahead of the last record's fetch.
        await TakeWithActionOnLastRecordAsync(consumer, fail: false, () =>
        {
            consumer.Resume(resumed);
            consumer.Seek(new TopicPartitionOffset(Topic, 2, 3));
        });

        await Assert.That(GetPositions(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(3L);
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(3L);
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(resumed)).IsFalse();
    }

    [Test]
    [Arguments(OffsetStoreTiming.AfterProcessing)]
    [Arguments(OffsetStoreTiming.OnDelivery)]
    public async Task Take_DisabledAutoStore_DoesNotStage(OffsetStoreTiming timing)
    {
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            OffsetCommitMode.Auto, timing, enableAutoOffsetStore: false, BufferedFetch(0, 0, 5));

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync().Take(3))
        {
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
    }

    [Test]
    public async Task Take_OnDelivery_StagesRecordBeforeItIsProcessed()
    {
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            OffsetCommitMode.Auto, OffsetStoreTiming.OnDelivery, BufferedFetch(0, 0, 5));

        await LeaveTakeLoopAsync(consumer, 3, exitOffset: 2, LastRecordExit.Throw);

        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(3L);
    }

    [Test]
    [Timeout(30_000)]
    public async Task InMemoryConsumer_Take_NextRunContinuesAfterLastRecord(CancellationToken cancellationToken)
    {
        InMemoryKafkaCluster cluster = await CreateJobsAsync(9);
        var offsets = new List<long>();

        // The third run takes the last available records, so waiting for another one would hang.
        for (int run = 0; run < 3; run++)
        {
            await using InMemoryConsumer<string, string> consumer = CreateJobsConsumer(cluster);
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellationToken).Take(3))
            {
                offsets.Add(record.Offset);
            }

            await consumer.CloseAsync(cancellationToken);
        }

        await Assert.That(offsets.SequenceEqual(Enumerable.Range(0, 9).Select(static offset => (long)offset))).IsTrue();
        await Assert.That(await GetJobsCommitAsync(cluster)).IsEqualTo(9L);
    }

    [Test]
    [MatrixDataSource]
    public async Task InMemoryConsumer_TakeLoopLeavesEarly_DoesNotCommitThatRecord(
        [Matrix(LastRecordExit.Break, LastRecordExit.Throw)] LastRecordExit exit,
        [Matrix(1L, 2L)] long exitOffset)
    {
        InMemoryKafkaCluster cluster = await CreateJobsAsync(5);
        await using InMemoryConsumer<string, string> consumer = CreateJobsConsumer(cluster);

        await LeaveTakeLoopAsync(consumer, 3, exitOffset, exit);
        await consumer.CloseAsync();

        await Assert.That(await GetJobsCommitAsync(cluster)).IsEqualTo(exitOffset);
    }

    [Test]
    public async Task InMemoryConsumer_TakeAfterAnotherOperator_LeavesLastRecordForExplicitCommit()
    {
        InMemoryKafkaCluster cluster = await CreateJobsAsync(5);
        await using InMemoryConsumer<string, string> consumer = CreateJobsConsumer(cluster);

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync().Where(static _ => true).Take(3))
        {
        }

        await Assert.That(await GetJobsCommitAsync(cluster)).IsEqualTo(2L);
        await consumer.CommitAsync();
        await Assert.That(await GetJobsCommitAsync(cluster)).IsEqualTo(3L);
    }

    [Test]
    [Arguments(OffsetCommitMode.Manual, true)]
    [Arguments(OffsetCommitMode.Auto, false)]
    public async Task InMemoryConsumer_TakeWithoutAutomaticCommits_CommitsNothing(OffsetCommitMode mode, bool autoStore)
    {
        InMemoryKafkaCluster cluster = await CreateJobsAsync(5);
        await using InMemoryConsumer<string, string> consumer = CreateJobsConsumer(cluster, mode, autoStore);

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync().Take(3))
        {
        }

        await consumer.CloseAsync();
        await Assert.That(await GetJobsCommitAsync(cluster)).IsNull();
    }

    [Test]
    public async Task InMemoryConsumer_CloseOnLastTakenRecord_EndsLoopWithoutCommittingIt()
    {
        InMemoryKafkaCluster cluster = await CreateJobsAsync(5);
        await using InMemoryConsumer<string, string> consumer = CreateJobsConsumer(cluster);

        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync().Take(3))
        {
            if (record.Offset == 2)
            {
                await consumer.CloseAsync();
            }
        }

        await Assert.That(await GetJobsCommitAsync(cluster)).IsEqualTo(2L);
    }

    [Test]
    public async Task InMemoryConsumer_CommitFailsAfterLastTakenRecord_ThrowsAndDoesNotCommit()
    {
        InMemoryKafkaCluster cluster = await CreateJobsAsync(1);
        await using InMemoryConsumer<string, string> consumer = CreateJobsConsumer(cluster);
        var failure = new InvalidOperationException("commit failed");
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.Commit, "jobs", 0, "workers"), failure);

        InvalidOperationException? actual = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync().Take(1))
            {
            }
        });

        await Assert.That(actual).IsSameReferenceAs(failure);
        await Assert.That(await GetJobsCommitAsync(cluster)).IsNull();
    }

    private static async Task TakeWithActionOnLastRecordAsync(
        IKafkaConsumer<string, string> consumer, bool fail, Action action)
    {
        try
        {
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync().Take(3))
            {
                if (record.Offset != 2)
                {
                    continue;
                }

                action();
                if (fail)
                {
                    throw new InvalidOperationException("processing failed");
                }
            }
        }
        catch (InvalidOperationException ex) when (fail && ex.Message == "processing failed")
        {
        }
    }

    private static async Task LeaveTakeLoopAsync(
        IKafkaConsumer<string, string> consumer, int count, long exitOffset, LastRecordExit exit)
    {
        try
        {
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync().Take(count))
            {
                if (record.Offset != exitOffset)
                {
                    continue;
                }

                if (exit == LastRecordExit.Throw)
                {
                    throw new InvalidOperationException("processing failed");
                }

                break;
            }
        }
        catch (InvalidOperationException ex) when (ex.Message == "processing failed")
        {
        }
    }

    private static async Task<InMemoryKafkaCluster> CreateJobsAsync(int count)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < count; i++)
        {
            await producer.ProduceAsync("jobs", "key", $"value-{i}");
        }

        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateJobsConsumer(
        InMemoryKafkaCluster cluster, OffsetCommitMode mode = OffsetCommitMode.Auto, bool autoStore = true)
    {
        var consumer = new InMemoryConsumer<string, string>(cluster, new InMemoryConsumerOptions
        {
            GroupId = "workers",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = mode,
            EnableAutoOffsetStore = autoStore
        });
        consumer.Subscribe("jobs");
        return consumer;
    }

    private static async Task<long?> GetJobsCommitAsync(InMemoryKafkaCluster cluster)
    {
        await using var admin = new InMemoryAdminClient(cluster);
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");
        return offsets.TryGetValue(new TopicPartition("jobs", 0), out long offset) ? offset : null;
    }
}
