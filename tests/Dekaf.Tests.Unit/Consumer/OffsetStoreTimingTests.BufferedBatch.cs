using System.Reflection;
using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class OffsetStoreTimingTests
{
    [Test]
    public async Task BufferedBatch_HandlerThrows_LeavesEveryPartitionUnstaged()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(
            BufferedFetch(0, 0, 2), BufferedFetch(1, 0, 2), BufferedFetch(0, 2, 2));

        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync().Batch(6))
            {
                await Assert.That(batch.Count).IsEqualTo(6);
                // Failing after processing part of the application batch proves none of it.
                foreach (ConsumeResult<string, string> record in batch)
                {
                    if (record.Partition == 1)
                    {
                        throw new InvalidOperationException("batch processing failed");
                    }
                }
            }
        }).Throws<InvalidOperationException>();

        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
        await Assert.That(GetPositions(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(4L);
        await Assert.That(GetPositions(consumer)[new TopicPartition(Topic, 1)]).IsEqualTo(2L);
    }

    [Test]
    public async Task BufferedBatch_NextBatch_StagesAllPreviousPartitionsWithoutStagingCurrentBatch()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 2), BufferedFetch(1, 0, 6));
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches = consumer.ConsumeAsync().Batch(3).GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        IReadOnlyDictionary<TopicPartition, long> offsets = GetDirtyStoredOffsets(consumer);
        await Assert.That(offsets[new TopicPartition(Topic, 0)]).IsEqualTo(2L);
        await Assert.That(offsets[new TopicPartition(Topic, 1)]).IsEqualTo(1L);
        await Assert.That(batches.Current[0].Offset).IsEqualTo(1L);
        await Assert.That(batches.Current[2].Offset).IsEqualTo(3L);
    }

    [Test]
    public async Task BufferedBatch_SecondHandlerThrows_KeepsOnlySuccessfulBatchProven()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 2), BufferedFetch(0, 2, 4));
        int batchCount = 0;
        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync().Batch(3))
            {
                if (++batchCount == 2)
                {
                    throw new InvalidOperationException("second batch failed");
                }
            }
        }).Throws<InvalidOperationException>();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(3L);
    }

    [Test]
    public async Task BufferedBatch_SeekDuringHandler_DiscardsCompletedFetchCheckpoint()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 2), BufferedFetch(1, 0, 6));
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches = consumer.ConsumeAsync().Batch(3).GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        consumer.Seek(new TopicPartitionOffset(Topic, 0, 0));

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(0L);
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 1)]).IsEqualTo(1L);
    }

    [Test]
    public async Task BufferedBatch_RevocationDuringHandler_DiscardsOnlyRevokedPartitionProof()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 2), BufferedFetch(1, 0, 6));
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches = consumer.ConsumeAsync().Batch(3).GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        // Publish the same invalidation marker as a coordinator revocation, before the
        // foreground poll has cleared the released fetch's partition.
        consumer.GetType().GetMethod("StagePendingFetchClear",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(consumer, [new TopicPartition(Topic, 0)]);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(new TopicPartition(Topic, 0))).IsFalse();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 1)]).IsEqualTo(1L);
    }

    [Test]
    public async Task BufferedBatch_ExplicitCommitAfterBreak_VouchesForEveryPartition()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 2), BufferedFetch(1, 0, 2));
        await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync().Batch(4))
        {
            break;
        }

        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(2L);
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 1)]).IsEqualTo(2L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BufferedBatch_DisabledAutoStore_NeverStagesAutomatically(bool eager)
    {
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto,
            eager ? OffsetStoreTiming.OnDelivery : OffsetStoreTiming.AfterProcessing,
            enableAutoOffsetStore: false, BufferedFetch(0, 0, 6));
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches = consumer.ConsumeAsync().Batch(2).GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
    }

    [Test]
    public async Task BufferedBatch_OnDelivery_PreservesEagerStaging()
    {
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, OffsetStoreTiming.OnDelivery,
            BufferedFetch(0, 0, 3));
        await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync().Batch(3))
        {
            await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(3L);
            break;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BufferedBatch_CancellationDuringFill_DoesNotProvePartialBatch(bool sourceCancellation)
    {
        using var cancellation = new CancellationTokenSource();
        var valueDeserializer = new CancelOnSecondValue(cancellation);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto,
            valueDeserializer, BufferedFetch(0, 0, 6));
        IAsyncEnumerable<IReadOnlyList<ConsumeResult<string, string>>> stream = consumer.ConsumeAsync(sourceCancellation ? cancellation.Token : default)
            .Batch(4, sourceCancellation ? default : cancellation.Token);
        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in stream)
            {
            }
        }).Throws<OperationCanceledException>();
        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
    }

    [Test]
    [Arguments(OffsetCommitMode.Auto, true)]
    [Arguments(OffsetCommitMode.Auto, false)]
    [Arguments(OffsetCommitMode.Manual, true)]
    [Arguments(OffsetCommitMode.Manual, false)]
    public async Task BufferedBatch_FailedFill_ExplicitCommitAndNextReadKeepUnreturnedRecords(
        OffsetCommitMode commitMode, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        // Value 4 is partition 1 offset 1: partition 0's fetch is already released by then.
        await using KafkaConsumer<string, string> consumer = CreateFailingFillConsumer(
            commitMode, failOnCall: 4, () => FailFill(cancellation, cancel), BufferedFetch(0, 0, 2), BufferedFetch(1, 0, 4));
        int returned = 0;

        // Batch(5) never fills, so nothing is returned before the failure.
        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync(cancellation.Token).Batch(5))
            {
                returned++;
            }
        }).Throws<Exception>();

        await Assert.That(returned).IsEqualTo(0);
        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(0L);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 1))).IsEqualTo(0L);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(0L);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition(Topic, 1)]).IsEqualTo(0L);
    }

    [Test]
    [Arguments(OffsetCommitMode.Auto, true)]
    [Arguments(OffsetCommitMode.Auto, false)]
    [Arguments(OffsetCommitMode.Manual, true)]
    [Arguments(OffsetCommitMode.Manual, false)]
    public async Task BufferedBatch_FailedFillAfterReturnedBatch_ExplicitCommitStopsAtReturnedBatch(
        OffsetCommitMode commitMode, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> consumer = CreateFailingFillConsumer(
            commitMode, failOnCall: 4, () => FailFill(cancellation, cancel), BufferedFetch(0, 0, 6));
        int returned = 0;

        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync(cancellation.Token).Batch(2))
            {
                returned++;
            }
        }).Throws<Exception>();

        await Assert.That(returned).IsEqualTo(1);
        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(2L);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(2L);
    }

    [Test]
    public async Task BufferedBatch_FailedFillAfterBreak_ExplicitCommitStillCommitsReturnedBatch()
    {
        using var cancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> consumer = CreateFailingFillConsumer(
            OffsetCommitMode.Auto, failOnCall: 4, () => FailFill(cancellation, cancel: true), BufferedFetch(0, 0, 6));
        await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync().Batch(2))
        {
            break;
        }

        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync(cancellation.Token).Batch(3))
            {
            }
        }).Throws<OperationCanceledException>();

        // The failed fill must not prove the abandoned batch by itself.
        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(2L);
    }

    [Test]
    public async Task BufferedBatch_CancelledWhileWaitingForRecords_ExplicitCommitSkipsPartialBatch()
    {
        using var cancellation = new CancellationTokenSource();
        await using var consumer = new KafkaConsumer<string, string>(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            OffsetCommitMode = OffsetCommitMode.Auto,
            QueuedMinMessages = 2
        }, Dekaf.Serialization.Serializers.String, Dekaf.Serialization.Serializers.String);
        SetInitialized(consumer);
        EnqueueBufferedFetches(consumer, [BufferedFetch(0, 0, 3)]);
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches =
            consumer.ConsumeAsync(cancellation.Token).Batch(2).GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();

        // Reads offset 2 and then waits: the prefetch buffer is empty.
        Task<bool> next = batches.MoveNextAsync().AsTask();
        await Assert.That(next.IsCompleted).IsFalse();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(3L);
        cancellation.Cancel();
        await Assert.That(async () => await next).Throws<OperationCanceledException>();

        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(2L);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(2L);
    }

    [Test]
    public async Task BufferedBatch_SeekDuringFailedFill_KeepsSoughtPosition()
    {
        using var cancellation = new CancellationTokenSource();
        KafkaConsumer<string, string>? target = null;
        await using KafkaConsumer<string, string> consumer = CreateFailingFillConsumer(
            OffsetCommitMode.Auto,
            failOnCall: 4,
            () =>
            {
                target!.Seek(new TopicPartitionOffset(Topic, 0, 40));
                FailFill(cancellation, cancel: true);
            },
            BufferedFetch(0, 0, 2),
            BufferedFetch(1, 0, 4));
        target = consumer;

        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync(cancellation.Token).Batch(5))
            {
            }
        }).Throws<OperationCanceledException>();

        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(40L);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 1))).IsEqualTo(0L);
    }

    [Test]
    public async Task BufferedBatch_FailedFill_RewindsToBrokerOffsetsWhenInterceptorReplacesThem()
    {
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                OffsetCommitMode = OffsetCommitMode.Auto,
                QueuedMinMessages = 1,
                Interceptors = [new ReplaceCoordinates()]
            },
            Dekaf.Serialization.Serializers.String,
            new FailOnValue(6, () => throw new InvalidOperationException("value cannot be read")));
        SetInitialized(consumer);
        EnqueueBufferedFetches(consumer, [BufferedFetch(0, 10, 4), BufferedFetch(1, 20, 4)]);
        int returned = 0;

        // The first batch returns partition 0 offsets 10-12. The second reads partition 0 offset 13
        // and partition 1 offset 20, then fails at partition 1 offset 21.
        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync().Batch(3))
            {
                returned++;
                await Assert.That(batch[0].Offset).IsEqualTo(0L);
            }
        }).Throws<Exception>();

        await Assert.That(returned).IsEqualTo(1);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(13L);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 1))).IsEqualTo(20L);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(13L);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition(Topic, 1)]).IsEqualTo(20L);
        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(13L);
        await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(new TopicPartition(Topic, 1))).IsFalse();
    }

    private sealed class ReplaceCoordinates : IConsumerInterceptor<string, string>
    {
        public ConsumeResult<string, string> OnConsume(ConsumeResult<string, string> result)
        {
            return new ConsumeResult<string, string>(
                topic: "replaced",
                partition: 7,
                offset: 0,
                keyData: default,
                isKeyNull: true,
                valueData: default,
                isValueNull: true,
                headers: null,
                timestampMs: 0,
                timestampType: TimestampType.CreateTime,
                leaderEpoch: null,
                keyDeserializer: null,
                valueDeserializer: null);
        }

        public void OnCommit(IReadOnlyList<TopicPartitionOffset> offsets)
        {
        }
    }

    private static void FailFill(CancellationTokenSource cancellation, bool cancel)
    {
        if (cancel)
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        }

        throw new InvalidOperationException("value cannot be read");
    }

    private static KafkaConsumer<string, string> CreateFailingFillConsumer(
        OffsetCommitMode commitMode, int failOnCall, Action fail, params PendingFetchData[] fetches)
    {
        KafkaConsumer<string, string> consumer = CreateInitializedConsumer(commitMode, new FailOnValue(failOnCall, fail));
        EnqueueBufferedFetches(consumer, fetches);
        return consumer;
    }

    private sealed class FailOnValue(int failOnCall, Action fail) : Dekaf.Serialization.IDeserializer<string>
    {
        private int _calls;

        public string Deserialize(ReadOnlyMemory<byte> data, Dekaf.Serialization.SerializationContext context)
        {
            if (++_calls == failOnCall)
            {
                fail();
            }

            return "value";
        }
    }

    [Test]
    public async Task BufferedBatch_FilteredRecords_DoNotProveBufferedPrefix()
    {
        await using var consumer = new KafkaConsumer<string, string>(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            OffsetCommitMode = OffsetCommitMode.Auto,
            QueuedMinMessages = 1,
            RecordFilter = new RejectOddOffsets()
        }, Dekaf.Serialization.Serializers.String, Dekaf.Serialization.Serializers.String);
        SetInitialized(consumer);
        InjectPendingFetch(consumer, BufferedFetch(0, 0, 6));
        await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync().Batch(2))
        {
            await Assert.That(batch[0].Offset).IsEqualTo(0L);
            await Assert.That(batch[1].Offset).IsEqualTo(2L);
            break;
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
    }

    [Test]
    public async Task BufferedBatch_SuccessfulBatch_IncludesReleasedFetchTrailingProgress()
    {
        PendingFetchData fetch = BufferedFetch(0, 0, 1, lastOffsetDelta: 3);
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(fetch, BufferedFetch(1, 0, 5));
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches = consumer.ConsumeAsync().Batch(2).GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(4L);
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 1)]).IsEqualTo(1L);
    }

    [Test]
    public async Task BufferedBatch_FinalPull_ProvesLastBatchEvenWhenStreamEnds()
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 4));
        using var cancellation = new CancellationTokenSource();
        await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches = consumer.ConsumeAsync(cancellation.Token).Batch(4).GetAsyncEnumerator();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
        cancellation.Cancel();
        await Assert.That(await batches.MoveNextAsync()).IsFalse();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(4L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BufferedBatch_StreamChange_PreservesExplicitCommitCheckpoints(bool nextBatchStream)
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 2), BufferedFetch(1, 0, 8));
        await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync().Batch(3))
        {
            break;
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();

        if (nextBatchStream)
        {
            await using IAsyncEnumerator<IReadOnlyList<ConsumeResult<string, string>>> batches = consumer.ConsumeAsync().Batch(2).GetAsyncEnumerator();
            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            await Assert.That(batches.Current[0].Partition).IsEqualTo(1);
            await Assert.That(batches.Current[0].Offset).IsEqualTo(1L);
            await Assert.That(GetDirtyStoredOffsets(consumer)).IsEmpty();
            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            // Proving the new stream must not automatically prove an abandoned partition.
            await Assert.That(GetDirtyStoredOffsets(consumer).ContainsKey(new TopicPartition(Topic, 0))).IsFalse();
        }
        else
        {
            await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync().GetAsyncEnumerator();
            await Assert.That(await records.MoveNextAsync()).IsTrue();
        }

        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(2L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BufferedBatch_StreamChange_ExplicitCommitPreservesNewerProvenOffset(bool nextBatchStream)
    {
        await using KafkaConsumer<string, string> consumer = CreateBufferedBatchConsumer(BufferedFetch(0, 0, 2), BufferedFetch(0, 2, 6));
        await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync().Batch(3))
        {
            break;
        }

        using var cancellation = new CancellationTokenSource();
        if (nextBatchStream)
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync(cancellation.Token).Batch(5))
            {
                cancellation.Cancel();
            }
        }
        else
        {
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cancellation.Token))
            {
                if (record.Offset == 7)
                {
                    cancellation.Cancel();
                }
            }
        }

        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(8L);
        consumer.StageExplicitCommitOffsetsForTesting();
        await Assert.That(GetDirtyStoredOffsets(consumer)[new TopicPartition(Topic, 0)]).IsEqualTo(8L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BufferedBatch_RejectedFetch_StagesOnlyWithoutUnfinishedPartitionBatch(bool unfinishedBatch)
    {
        using var cancellation = new CancellationTokenSource();
        var filter = new RejectAfterOffset(unfinishedBatch ? 0 : -1) { Cancellation = cancellation };
        await using var consumer = new KafkaConsumer<string, string>(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            OffsetCommitMode = OffsetCommitMode.Auto,
            QueuedMinMessages = 1,
            RecordFilter = filter
        }, Dekaf.Serialization.Serializers.String, Dekaf.Serialization.Serializers.String);
        SetInitialized(consumer);
        consumer.Assign(new TopicPartition(Topic, 0));
        GetFetchPositions(consumer)[new TopicPartition(Topic, 0)] = 0;
        GetPendingFetches(consumer).Enqueue(BufferedFetch(0, 0, 2));
        GetPendingFetches(consumer).Enqueue(BufferedFetch(0, 2, 2));
        // A later fetch cancels deterministically after both earlier fetches are flushed.
        GetPendingFetches(consumer).Enqueue(BufferedFetch(0, 4, 1));
        MarkManualAssignmentCurrent(consumer);

        await Assert.That(async () =>
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync(cancellation.Token).Batch(8))
            {
            }
        }).Throws<OperationCanceledException>();

        IReadOnlyDictionary<TopicPartition, long> offsets = GetDirtyStoredOffsets(consumer);
        if (unfinishedBatch)
        {
            await Assert.That(offsets).IsEmpty();
        }
        else
        {
            await Assert.That(offsets[new TopicPartition(Topic, 0)]).IsEqualTo(4L);
        }
    }

    private sealed class RejectAfterOffset(long acceptedOffset) : IConsumerRecordFilter
    {
        public CancellationTokenSource? Cancellation
        {
            get; set;
        }
        public bool ShouldDeserialize(in ConsumerRecordFilterContext record)
        {
            if (record.Offset == 4)
            {
                Cancellation?.Cancel();
            }

            return record.Offset == acceptedOffset;
        }
    }

    private sealed class RejectOddOffsets : IConsumerRecordFilter
    {
        public bool ShouldDeserialize(in ConsumerRecordFilterContext record)
        {
            return record.Offset % 2 == 0;
        }
    }

    private sealed class CancelOnSecondValue(CancellationTokenSource cancellation) : Dekaf.Serialization.IDeserializer<string>
    {
        private int _calls;
        public string Deserialize(ReadOnlyMemory<byte> data, Dekaf.Serialization.SerializationContext context)
        {
            if (++_calls == 2)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }

            return "value";
        }
    }

    private static PendingFetchData BufferedFetch(int partition, long offset, int count, int? lastOffsetDelta = null)
    {
        var records = new Dekaf.Protocol.Records.Record[count];
        for (int i = 0; i < count; i++)
        {
            records[i] = CreateRecord(i, "key", "value");
        }

        Dekaf.Protocol.Records.RecordBatch batch = CreateBatch(offset, records);
        batch.LastOffsetDelta = lastOffsetDelta ?? count - 1;
        return PendingFetchData.Create(Topic, partition, [batch]);
    }

    private static KafkaConsumer<string, string> CreateBufferedBatchConsumer(params PendingFetchData[] fetches)
    {
        KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto);
        EnqueueBufferedFetches(consumer, fetches);
        return consumer;
    }

    private static void EnqueueBufferedFetches(KafkaConsumer<string, string> consumer, PendingFetchData[] fetches)
    {
        consumer.Assign(fetches.Select(fetch => fetch.TopicPartition).Distinct().ToArray());
        foreach (PendingFetchData fetch in fetches)
        {
            GetFetchPositions(consumer)[fetch.TopicPartition] = 0;
            GetPendingFetches(consumer).Enqueue(fetch);
        }

        // As the consumer does after it enqueues: GetPosition reads the published head fetch.
        typeof(KafkaConsumer<string, string>)
            .GetMethod("PublishHeadFetch", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, null);
        MarkManualAssignmentCurrent(consumer);
    }
}
