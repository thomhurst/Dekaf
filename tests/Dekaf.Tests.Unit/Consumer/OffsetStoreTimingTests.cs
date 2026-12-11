using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.Testing;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Delivery-semantics tests for the default at-least-once offset staging
/// (<see cref="OffsetStoreTiming.AfterProcessing"/>) and the opt-in at-most-once
/// staging (<see cref="OffsetStoreTiming.OnDelivery"/>).
/// </summary>
public sealed partial class OffsetStoreTimingTests
{
    private const string Topic = "test-topic";
    private const int Partition = 0;

    // --- ConsumeAsync (await foreach) ---

    [Test]
    public async Task ConsumeAsync_ExceptionOnFirstRecord_LeavesRecordUnstagedForRedelivery()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(CancellationToken.None))
            {
                throw new InvalidOperationException("processing failed");
            }
        }).Throws<InvalidOperationException>();

        // The failing record must not be committable, but positions advance past it.
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(tp)).IsFalse();
        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(21L);
    }

    [Test]
    public async Task ConsumeAsync_ExceptionAfterProcessingSomeRecords_StagesOnlyProvenPrefix()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"),
                CreateRecord(2, "c", "three"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(CancellationToken.None))
            {
                if (result.Offset == 22)
                {
                    throw new InvalidOperationException("processing failed");
                }
            }
        }).Throws<InvalidOperationException>();

        // Records 20 and 21 were proven processed (the loop pulled past them); the
        // failing record 22 stays uncommitted and is redelivered after restart.
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(23L);
    }

    [Test]
    public async Task ConsumeAsync_PauseThenSeekOtherPartition_DoesNotStageInDoubtRecord()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);
        await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(CancellationToken.None).GetAsyncEnumerator();

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Offset).IsEqualTo(20L);

        consumer.Pause(tp);
        consumer.Seek(new TopicPartitionOffset(Topic, Partition + 1, 100));

        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(tp)).IsFalse();
    }

    [Test]
    public async Task ExplicitCommitStaging_ManualModeAfterPauseReconciliation_VouchesForInDoubtRecord()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Manual, fetch);
        var tp = new TopicPartition(Topic, Partition);
        await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(CancellationToken.None).GetAsyncEnumerator();

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Offset).IsEqualTo(20L);

        consumer.Pause(tp);
        consumer.Seek(new TopicPartitionOffset(Topic, Partition + 1, 100));
        consumer.StageExplicitCommitOffsetsForTesting();

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
    }

    [Test]
    public async Task ConsumeOne_DeserializerFailure_RewindsForRedelivery()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"),
                CreateRecord(2, "c", "three"))
        ]);
        var deserializer = new FailOnceDeserializer("two");
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, deserializer, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(TryConsumeOneFromPendingFetches(consumer, out ConsumeResult<string, string> first)).IsTrue();
        await Assert.That(first.Offset).IsEqualTo(20L);
        int fetchGeneration = first.FetchGeneration;
        RecordDeserializationException? failure = await Assert.That(() => TryConsumeOneFromPendingFetches(consumer, out _))
            .Throws<RecordDeserializationException>();

        // The hosted service decides the failed record's ownership from its fetch.
        await Assert.That(fetchGeneration).IsNotEqualTo(0);
        await Assert.That(failure!.FetchGeneration).IsEqualTo(fetchGeneration);
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(21L);
        await Assert.That(GetFetchPositions(consumer)[tp]).IsEqualTo(21L);
        await Assert.That(GetPendingFetches(consumer)).IsEmpty();

        InjectPendingFetch(consumer, PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(21,
                CreateRecord(0, "b", "two"),
                CreateRecord(1, "c", "three"))
        ]));

        await Assert.That(TryConsumeOneFromPendingFetches(consumer, out ConsumeResult<string, string> replay)).IsTrue();
        await Assert.That(replay.Offset).IsEqualTo(21L);
    }

    [Test]
    public async Task ConsumeAsync_DeserializerFailure_RewindsForRedelivery()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"),
                CreateRecord(2, "c", "three"))
        ]);
        var deserializer = new FailOnceDeserializer("two");
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, deserializer, fetch);
        var tp = new TopicPartition(Topic, Partition);

        int fetchGeneration = 0;
        RecordDeserializationException? failure = await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(CancellationToken.None))
            {
                await Assert.That(result.Offset).IsEqualTo(20L);
                fetchGeneration = result.FetchGeneration;
            }
        }).Throws<RecordDeserializationException>();

        await Assert.That(fetchGeneration).IsNotEqualTo(0);
        await Assert.That(failure!.FetchGeneration).IsEqualTo(fetchGeneration);
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(21L);
        await Assert.That(GetFetchPositions(consumer)[tp]).IsEqualTo(21L);
        await Assert.That(GetPendingFetches(consumer)).IsEmpty();

        InjectPendingFetch(consumer, PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(21,
                CreateRecord(0, "b", "two"),
                CreateRecord(1, "c", "three"))
        ]));

        long? replayOffset = null;
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(CancellationToken.None))
        {
            replayOffset = result.Offset;
            break;
        }

        await Assert.That(replayOffset).IsEqualTo(21L);
    }

    [Test]
    public async Task ConsumeAsync_LoopDrainsFetchAndContinues_StagesEverything()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);
        using var cts = new CancellationTokenSource();

        try
        {
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
            {
                if (result.Offset == 21)
                {
                    // Cancel without breaking: the next MoveNextAsync proves this record
                    // was processed, flushes the fetch boundary, then observes cancellation.
                    cts.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Depending on where cancellation is observed the enumerator may throw.
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
    }

    [Test]
    public async Task ConsumeAsync_BreakAfterProcessing_LastRecordStaysUnproven()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(CancellationToken.None))
        {
            if (result.Offset == 21)
            {
                break; // Dispose without pulling again: record 21 remains in doubt.
            }
        }

        // Record 20 was proven (the loop pulled record 21); record 21 was processed but
        // the enumerator cannot distinguish break from failure, so it stays unstaged.
        // Call CommitAsync() before breaking for an exact handoff.
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
    }

    [Test]
    public async Task ConsumeAsync_NewStreamProvesRetainedRecord()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await using (IAsyncEnumerator<ConsumeResult<string, string>> firstStream = consumer.ConsumeAsync(CancellationToken.None).GetAsyncEnumerator())
        {
            await Assert.That(await firstStream.MoveNextAsync()).IsTrue();
            await Assert.That(firstStream.Current.Offset).IsEqualTo(20L);
        }

        await using (IAsyncEnumerator<ConsumeResult<string, string>> secondStream = consumer.ConsumeAsync(CancellationToken.None).GetAsyncEnumerator())
        {
            await Assert.That(await secondStream.MoveNextAsync()).IsTrue();
            await Assert.That(secondStream.Current.Offset).IsEqualTo(21L);
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
    }

    [Test]
    public async Task ExplicitCommitStaging_AfterBreak_VouchesForInDoubtRecord()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(CancellationToken.None))
        {
            if (result.Offset == 21)
            {
                break;
            }
        }

        consumer.StageExplicitCommitOffsetsForTesting();

        // Explicit commit is the caller vouching for everything delivered so far.
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
    }

    [Test]
    public async Task ExplicitCommitStaging_AfterSeek_DoesNotRestoreInDoubtRecord()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(await consumer.ConsumeOneAsync(
            TimeSpan.FromSeconds(1),
            CancellationToken.None)).IsNotNull();

        consumer.Seek(new TopicPartitionOffset(Topic, Partition, 100));
        consumer.StageExplicitCommitOffsetsForTesting();

        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(100L);
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(100L);
    }

    [Test]
    public async Task IncrementalUnassign_AfterConsume_ExplicitCommitStagingDoesNotResurrectRevokedPartition()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        // Yield offset 20: the active snapshot now holds position 21.
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).IsNotNull();

        consumer.IncrementalUnassign([tp]);
        consumer.StageExplicitCommitOffsetsForTesting();

        // Partition removal cleared all per-partition state; the stale snapshot must not
        // bring the revoked partition's position or staged offset back to life.
        await Assert.That(GetPositions(consumer).ContainsKey(tp)).IsFalse();
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(tp)).IsFalse();
    }

    // --- ConsumeBatchAsync ---

    [Test]
    public async Task ConsumeBatchAsync_ExceptionWhileProcessingBatch_LeavesBatchUnstaged()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(async () =>
        {
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeResult<string, string> _ in batch)
                {
                }

                throw new InvalidOperationException("processing failed");
            }
        }).Throws<InvalidOperationException>();

        // The whole batch is in doubt — nothing pulled past it, nothing staged.
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(tp)).IsFalse();
    }

    [Test]
    public async Task ConsumeBatchAsync_NextPullProvesBatch_StagesIteratedRecords()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);
        using var cts = new CancellationTokenSource();

        try
        {
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(cts.Token))
            {
                foreach (ConsumeResult<string, string> _ in batch)
                {
                }
                // Cancel without breaking: the next MoveNextAsync proves this batch
                // was processed before the loop observes cancellation.
                cts.Cancel();
            }
        }
        catch (OperationCanceledException)
        {
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
    }

    [Test]
    public async Task ConsumeBatchAsync_ExplicitCommitStagingInAutoMode_VouchesForIteratedRecords()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(async () =>
        {
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeResult<string, string> _ in batch)
                {
                }

                consumer.StageExplicitCommitOffsetsForTesting();
                throw new InvalidOperationException("stop after explicit handoff");
            }
        }).Throws<InvalidOperationException>();

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
    }

    [Test]
    public async Task ConsumeRawBatchAsync_ExplicitCommitStagingInAutoMode_VouchesForIteratedRecords()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(async () =>
        {
            await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeRawRecord _ in batch)
                {
                }

                consumer.StageExplicitCommitOffsetsForTesting();
                throw new InvalidOperationException("stop after explicit handoff");
            }
        }).Throws<InvalidOperationException>();

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
    }

    [Test]
    public async Task ConsumeBatchAsync_OnDelivery_StagesEachIteratedRecordImmediately()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            OffsetCommitMode.Auto, OffsetStoreTiming.OnDelivery, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(async () =>
        {
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeResult<string, string> _ in batch)
                {
                    await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
                    throw new InvalidOperationException("stop during batch processing");
                }
            }
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ConsumeRawBatchAsync_OnDelivery_StagesEachIteratedRecordImmediately()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            OffsetCommitMode.Auto, OffsetStoreTiming.OnDelivery, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(async () =>
        {
            await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeRawRecord _ in batch)
                {
                    await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
                    throw new InvalidOperationException("stop during batch processing");
                }
            }
        }).Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumeBatch_OnDeliveryAfterStoredSlotRemoved_StoresInCurrentSlot(bool raw)
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            OffsetCommitMode.Auto, OffsetStoreTiming.OnDelivery, fetch);
        var tp = new TopicPartition(Topic, Partition);
        MethodInfo removeStoredOffset = typeof(KafkaConsumer<string, string>).GetMethod(
            "RemoveStoredOffset", BindingFlags.NonPublic | BindingFlags.Instance)!;
        int delivered = 0;

        // The first store caches the fetch's slot; removing that slot must send the next
        // store to the map again instead of into the removed slot.
        void Deliver()
        {
            if (++delivered == 1)
            {
                removeStoredOffset.Invoke(consumer, [tp]);
            }
        }

        await Assert.That(async () =>
        {
            if (raw)
            {
                await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(CancellationToken.None))
                {
                    foreach (ConsumeRawRecord _ in batch)
                    {
                        Deliver();
                    }

                    throw new InvalidOperationException("stop after the batch");
                }
            }
            else
            {
                await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(CancellationToken.None))
                {
                    foreach (ConsumeResult<string, string> _ in batch)
                    {
                        Deliver();
                    }

                    throw new InvalidOperationException("stop after the batch");
                }
            }
        }).Throws<InvalidOperationException>();

        await Assert.That(delivered).IsEqualTo(2);
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumeBatch_OnDeliveryWithAutoStoreDisabled_DoesNotStage(bool raw)
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            OffsetCommitMode.Auto, OffsetStoreTiming.OnDelivery, enableAutoOffsetStore: false, fetch);

        await Assert.That(async () =>
        {
            if (raw)
            {
                await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(CancellationToken.None))
                {
                    foreach (ConsumeRawRecord _ in batch)
                    {
                        throw new InvalidOperationException("stop during batch processing");
                    }
                }
            }
            else
            {
                await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(CancellationToken.None))
                {
                    foreach (ConsumeResult<string, string> _ in batch)
                    {
                        throw new InvalidOperationException("stop during batch processing");
                    }
                }
            }
        }).Throws<InvalidOperationException>();

        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
    }

    [Test]
    public async Task ConsumeBatchAsync_DeserializerFailure_RewindsForRedelivery()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"),
                CreateRecord(2, "c", "three"))
        ]);
        var deserializer = new FailOnceDeserializer("two");
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, deserializer, fetch);
        var tp = new TopicPartition(Topic, Partition);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync(CancellationToken.None).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using (ConsumeBatch<string, string>.Enumerator records = batches.Current.GetEnumerator())
        {
            await Assert.That(records.MoveNext()).IsTrue();
            await Assert.That(records.Current.Offset).IsEqualTo(20L);
            bool threw = false;
            try
            {
                records.MoveNext();
            }
            catch (RecordDeserializationException)
            {
                threw = true;
            }

            await Assert.That(threw).IsTrue();
            await Assert.That(records.MoveNext()).IsFalse();
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(21L);
        await Assert.That(GetFetchPositions(consumer)[tp]).IsEqualTo(21L);
        await Assert.That(GetPendingFetches(consumer)).IsEmpty();

        InjectPendingFetch(consumer, PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(21,
                CreateRecord(0, "b", "two"),
                CreateRecord(1, "c", "three"))
        ]));

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.First().Offset).IsEqualTo(21L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumeBatch_FullyEnumeratedBreakThenCommitStaging_VouchesForBatch(bool raw)
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        if (raw)
        {
            await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeRawRecord _ in batch)
                {
                }

                break;
            }
        }
        else
        {
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeResult<string, string> _ in batch)
                {
                }

                break;
            }
        }

        consumer.StageExplicitCommitOffsetsForTesting();

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
        await Assert.That(GetPendingFetches(consumer)).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumeBatch_NewStreamSkipsRetainedExhaustedFetch(bool raw)
    {
        var firstFetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20, CreateRecord(0, "a", "one"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, firstFetch);
        var tp = new TopicPartition(Topic, Partition);

        if (raw)
        {
            await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeRawRecord _ in batch)
                {
                }

                break;
            }
        }
        else
        {
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(CancellationToken.None))
            {
                foreach (ConsumeResult<string, string> _ in batch)
                {
                }

                break;
            }
        }

        GetPendingFetches(consumer).Enqueue(PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(30, CreateRecord(0, "b", "two"))
        ]));

        if (raw)
        {
            await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync(CancellationToken.None).GetAsyncEnumerator();
            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            await Assert.That(batches.Current.Select(record => record.Offset).ToArray()).IsEquivalentTo([30L]);
        }
        else
        {
            await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync(CancellationToken.None).GetAsyncEnumerator();
            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            await Assert.That(batches.Current.Select(record => record.Offset).ToArray()).IsEquivalentTo([30L]);
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
    }

    // --- ConsumeOneAsync ---

    [Test]
    public async Task ConsumeOneAsync_DefersStagingUntilNextCall()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).IsNotNull();
        // First record delivered but not yet proven processed — nothing staged.
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(tp)).IsFalse();

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).IsNotNull();
        // Second call proved the first record; staging happens at the fetch-boundary
        // flush, which runs on the next call after the fetch is drained.
        await Assert.That(TryConsumeOneFromPendingFetches(consumer, out _)).IsFalse();
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(22L);
    }

    [Test]
    public async Task ConsumeOneAsync_OnDeliveryTiming_StagesImmediately()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            OffsetCommitMode.Auto, OffsetStoreTiming.OnDelivery, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).IsNotNull();

        // At-most-once: committable the moment the record is handed out.
        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
    }

    [Test]
    public async Task ExplicitCommitStaging_InAutoMode_StagesInFlightRecord()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).IsNotNull();
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(tp)).IsFalse();

        consumer.StageExplicitCommitOffsetsForTesting();

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
    }

    [Test]
    public async Task ConsumeOneAsync_PauseBeforeNextPoll_StagesProcessedRecord()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).IsNotNull();

        consumer.Pause(tp);
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None)).IsNull();

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(21L);
    }

    [Test]
    public async Task CommitAsync_ThenClose_DoesNotRegressActiveConsumedOffset()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateGroupedCommitCapturingConsumer(requests);
        InjectPendingFetch(consumer, PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]));
        await using (IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(CancellationToken.None).GetAsyncEnumerator())
        {
            await Assert.That(await records.MoveNextAsync()).IsTrue();
            await Assert.That(await records.MoveNextAsync()).IsTrue();
        }

        await consumer.CommitAsync(CancellationToken.None);
        await consumer.CloseAsync();

        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(requests.SelectMany(request => request.Topics)
            .SelectMany(topic => topic.Partitions)
            .Select(partition => partition.CommittedOffset))
            .IsEquivalentTo([22L, 22L]);
    }

    [Test]
    public async Task ExplicitCommitStaging_AfterSwitchingToBatch_IgnoresStaleActiveSnapshot()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"),
                CreateRecord(2, "c", "three"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var tp = new TopicPartition(Topic, Partition);

        await using (IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(CancellationToken.None).GetAsyncEnumerator())
        {
            await Assert.That(await records.MoveNextAsync()).IsTrue();
            await Assert.That(records.Current.Offset).IsEqualTo(20L);
        }

        await using (IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync(CancellationToken.None).GetAsyncEnumerator())
        {
            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            await Assert.That(batches.Current.Select(record => record.Offset).ToArray())
                .IsEquivalentTo([21L, 22L]);

            consumer.StageExplicitCommitOffsetsForTesting();
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)[tp]).IsEqualTo(23L);
        await Assert.That(GetPositions(consumer)[tp]).IsEqualTo(23L);
        await Assert.That(GetPendingFetches(consumer)).IsEmpty();
    }

    // --- Close path ---

    [Test]
    public async Task CloseAsync_AutoCommit_CommitsProvenRecordsButNotInDoubtRecord()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateGroupedCommitCapturingConsumer(requests);
        var tp = new TopicPartition(Topic, Partition);
        InjectPendingFetch(consumer, PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(10,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]));

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).IsNotNull();
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).IsNotNull();

        // Record 10 is proven (second call pulled past it); record 11 is in doubt.
        await consumer.CloseAsync();

        await Assert.That(requests.Count).IsEqualTo(1);
        OffsetCommitRequestPartition committed = requests.Single().Topics.Single().Partitions.Single();
        await Assert.That(committed.CommittedOffset).IsEqualTo(11L);
    }

    // --- InMemoryConsumer parity ---

    [Test]
    public async Task InMemoryConsumer_Default_DoesNotCommitInDoubtRecordOnClose()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "one");
        await producer.ProduceAsync("jobs", "b", "two");
        consumer.Subscribe("jobs");

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))).IsNotNull();
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))).IsNotNull();
        await consumer.CloseAsync();

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");

        // First record proven by the second consume call; second record in doubt.
        await Assert.That(offsets[partition]).IsEqualTo(1);
    }

    [Test]
    public async Task InMemoryConsumer_ConsumeAsync_CancellationProvesProcessedRecord()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);
        using var cts = new CancellationTokenSource();

        await producer.ProduceAsync("jobs", "a", "one");
        consumer.Subscribe("jobs");

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
        {
            cts.Cancel();
        }

        await consumer.CloseAsync();
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");

        await Assert.That(offsets[partition]).IsEqualTo(1);
    }

    [Test]
    public async Task InMemoryConsumer_CommitAsync_VouchesForInDoubtRecord()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "one");
        consumer.Subscribe("jobs");

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))).IsNotNull();
        await consumer.CommitAsync();

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");
        await Assert.That(offsets[partition]).IsEqualTo(1);
    }

    [Test]
    public async Task InMemoryConsumer_OnDelivery_CommitsImmediately()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                OffsetStoreTiming = OffsetStoreTiming.OnDelivery
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "one");
        consumer.Subscribe("jobs");

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))).IsNotNull();

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");
        await Assert.That(offsets[partition]).IsEqualTo(1);
    }

    [Test]
    public async Task InMemoryConsumer_NextConsumeCallCommitsProvenRecord()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "one");
        await producer.ProduceAsync("jobs", "b", "two");
        consumer.Subscribe("jobs");

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))).IsNotNull();
        IReadOnlyDictionary<TopicPartition, long> offsetsAfterFirst = await admin.ListConsumerGroupOffsetsAsync("workers");

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))).IsNotNull();
        IReadOnlyDictionary<TopicPartition, long> offsetsAfterSecond = await admin.ListConsumerGroupOffsetsAsync("workers");

        await Assert.That(offsetsAfterFirst.ContainsKey(partition)).IsFalse();
        await Assert.That(offsetsAfterSecond[partition]).IsEqualTo(1);
    }

    [Test]
    public async Task InMemoryConsumer_AssignOfTheSamePartitionKeepsInDoubtRecord()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "one");
        consumer.Assign(partition);

        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
        consumer.Assign(partition);
        // The partition stays assigned, so the next poll still proves the record processed.
        ConsumeResult<string, string>? next = await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(first!.Value.Offset).IsEqualTo(0L);
        await Assert.That(next).IsNull();
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");
        await Assert.That(offsets[partition]).IsEqualTo(1);
    }

    [Test]
    public async Task InMemoryConsumer_IncrementalReassignmentDiscardsInDoubtRecord()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "one");
        consumer.Assign(partition);

        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);
        ConsumeResult<string, string>? replay = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(first!.Value.Offset).IsEqualTo(0L);
        await Assert.That(replay!.Value.Offset).IsEqualTo(0L);
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");
        await Assert.That(offsets.ContainsKey(partition)).IsFalse();
    }

    [Test]
    public async Task InMemoryConsumer_DeserializerFailure_RedeliversWithoutCommitting()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            Serializers.String,
            new FailOnceDeserializer("two"),
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "two");
        consumer.Assign(partition);

        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1)))
            .Throws<RecordDeserializationException>();
        ConsumeResult<string, string>? replay = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(replay!.Value.Offset).IsEqualTo(0L);
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");
        await Assert.That(offsets.ContainsKey(partition)).IsFalse();
    }

    // --- Harness ---

    private static KafkaConsumer<string, string> CreateInitializedConsumer(
        OffsetCommitMode offsetCommitMode,
        params PendingFetchData[] fetches)
    {
        return CreateInitializedConsumer(offsetCommitMode, OffsetStoreTiming.AfterProcessing, fetches);
    }

    private static KafkaConsumer<string, string> CreateInitializedConsumer(
        OffsetCommitMode offsetCommitMode,
        OffsetStoreTiming offsetStoreTiming,
        params PendingFetchData[] fetches)
    {
        return CreateInitializedConsumer(offsetCommitMode, offsetStoreTiming, Serializers.String, true, fetches);
    }

    private static KafkaConsumer<string, string> CreateInitializedConsumer(
        OffsetCommitMode offsetCommitMode,
        OffsetStoreTiming offsetStoreTiming,
        bool enableAutoOffsetStore,
        params PendingFetchData[] fetches)
    {
        return CreateInitializedConsumer(
            offsetCommitMode, offsetStoreTiming, Serializers.String, enableAutoOffsetStore, fetches);
    }

    private static KafkaConsumer<string, string> CreateInitializedConsumer(
        OffsetCommitMode offsetCommitMode,
        IDeserializer<string> valueDeserializer,
        params PendingFetchData[] fetches)
    {
        return CreateInitializedConsumer(
            offsetCommitMode, OffsetStoreTiming.AfterProcessing, valueDeserializer, true, fetches);
    }

    private static KafkaConsumer<string, string> CreateInitializedConsumer(
        OffsetCommitMode offsetCommitMode,
        OffsetStoreTiming offsetStoreTiming,
        IDeserializer<string> valueDeserializer,
        bool enableAutoOffsetStore,
        params PendingFetchData[] fetches)
    {
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                OffsetCommitMode = offsetCommitMode,
                OffsetStoreTiming = offsetStoreTiming,
                EnableAutoOffsetStore = enableAutoOffsetStore,
                QueuedMinMessages = 1,
                FetchMaxWaitMs = 200
            },
            Serializers.String,
            valueDeserializer,
            loggerFactory: null);

        SetInitialized(consumer);

        foreach (PendingFetchData fetch in fetches)
        {
            InjectPendingFetch(consumer, fetch);
        }

        return consumer;
    }

    private static KafkaConsumer<string, string> CreateGroupedCommitCapturingConsumer(
        List<OffsetCommitRequest> requests)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();

        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = "group-a",
                        NodeId = 0,
                        Host = "localhost",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));

        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OffsetCommitRequest request = call.Arg<OffsetCommitRequest>()!;
                requests.Add(request);
                return ValueTask.FromResult(new OffsetCommitResponse
                {
                    Topics = request.Topics.Select(topic => new OffsetCommitResponseTopic
                    {
                        Name = topic.Name,
                        Partitions = topic.Partitions.Select(partition => new OffsetCommitResponsePartition
                        {
                            PartitionIndex = partition.PartitionIndex,
                            ErrorCode = ErrorCode.None
                        }).ToList()
                    }).ToList()
                });
            });

        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }],
            Topics = []
        });
        metadataManager.SetApiVersion(
            ApiKey.FindCoordinator,
            FindCoordinatorRequest.LowestSupportedVersion,
            FindCoordinatorRequest.HighestSupportedVersion);
        metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            9);

        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "group-a",
                OffsetCommitMode = OffsetCommitMode.Auto,
                QueuedMinMessages = 1,
                FetchMaxWaitMs = 200
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager);

        SetInitialized(consumer);
        MarkManualAssignmentCurrent(consumer);
        return consumer;
    }

    private static void InjectPendingFetch(KafkaConsumer<string, string> consumer, PendingFetchData fetch)
    {
        var tp = new TopicPartition(fetch.Topic, fetch.PartitionIndex);
        consumer.Assign(tp);
        GetFetchPositions(consumer)[tp] = 0;
        GetPendingFetches(consumer).Enqueue(fetch);
    }

    private static void SetInitialized(KafkaConsumer<string, string> consumer)
    {
        GetField("_initialized").SetValue(consumer, true);
    }

    private static void MarkManualAssignmentCurrent(KafkaConsumer<string, string> consumer)
    {
        FieldInfo assignmentVersion = GetField("_assignmentEnsureVersion");
        GetField("_lastManualAssignmentEnsureVersion").SetValue(consumer, assignmentVersion.GetValue(consumer));
    }

    private static IReadOnlyDictionary<TopicPartition, long> GetDirtyStoredOffsets(
        KafkaConsumer<string, string> consumer)
    {
        return consumer.DirtyStoredOffsetsForTest;
    }

    private static ConcurrentDictionary<TopicPartition, long> GetPositions(
        KafkaConsumer<string, string> consumer)
    {
        return (ConcurrentDictionary<TopicPartition, long>)GetField("_positions").GetValue(consumer)!;
    }

    private static ConcurrentDictionary<TopicPartition, long> GetFetchPositions(
        KafkaConsumer<string, string> consumer)
    {
        return (ConcurrentDictionary<TopicPartition, long>)GetField("_fetchPositions").GetValue(consumer)!;
    }

    private static Queue<PendingFetchData> GetPendingFetches(KafkaConsumer<string, string> consumer)
    {
        return (Queue<PendingFetchData>)GetField("_pendingFetches").GetValue(consumer)!;
    }

    private static bool TryConsumeOneFromPendingFetches(
        KafkaConsumer<string, string> consumer,
        out ConsumeResult<string, string> result)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("TryConsumeOneFromPendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("TryConsumeOneFromPendingFetches method not found.");

        object?[] args = [null];
        bool consumed;
        try
        {
            consumed = (bool)method.Invoke(consumer, args)!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }

        result = args[0] is ConsumeResult<string, string> consumeResult
            ? consumeResult
            : default;
        return consumed;
    }

    private sealed class FailOnceDeserializer(string rejectedValue) : IDeserializer<string>
    {
        private bool _failed;

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            string value = Encoding.UTF8.GetString(data.Span);
            if (!_failed && value == rejectedValue)
            {
                _failed = true;
                throw new InvalidOperationException("deserialization failed");
            }

            return value;
        }
    }

    private static FieldInfo GetField(string fieldName)
    {
        return typeof(KafkaConsumer<string, string>).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException($"{fieldName} field not found.");
    }

    private static RecordBatch CreateBatch(long baseOffset, params Record[] records)
    {
        return new RecordBatch
        {
            BaseOffset = baseOffset,
            BaseTimestamp = 1700000000000L,
            Attributes = 0,
            Records = records
        };
    }

    private static Record CreateRecord(int offsetDelta, string key, string value)
    {
        return new Record
        {
            OffsetDelta = offsetDelta,
            TimestampDelta = 0,
            Key = Encoding.UTF8.GetBytes(key),
            IsKeyNull = false,
            Value = Encoding.UTF8.GetBytes(value),
            IsValueNull = false,
            Headers = null,
            HeaderCount = 0
        };
    }
}
