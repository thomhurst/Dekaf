using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// A rebalance callback can run on a background task while the application reads or processes a
/// record. Its calls must leave the queues of fetched records, which the read owns, untouched.
/// </summary>
public sealed partial class ConsumerAssignmentFastPathTests
{
    private static readonly TopicPartition s_partition0 = new("test-topic", 0);

    [Test]
    public async Task CallbackCommitAsync_WhileRecordIsProcessed_LeavesFetchedRecordsAndRecordInProcessAlone()
    {
        await using CallbackHarness harness = await CreateReadingHarnessAsync(async (consumer, pending) =>
        {
            await consumer.CommitAsync(CancellationToken.None);

            // The application still processes offset 11; it requested the record after 10.
            await Assert.That(pending.LastYieldedOffset).IsEqualTo(11);
            await Assert.That(pending.ProvenOffset).IsEqualTo(10);
            await Assert.That(consumer.DirtyStoredOffsetsForTest.ContainsKey(s_partition0)).IsFalse();
            await Assert.That(GetQueuedFetches(consumer).Peek()).IsSameReferenceAs(pending);
        });
    }

    [Test]
    public async Task CallbackGetPosition_WhileRecordIsProcessed_ReturnsConsumedPositionWithoutChangingIt()
    {
        await using CallbackHarness harness = await CreateReadingHarnessAsync(async (consumer, _) =>
        {
            ConcurrentDictionary<TopicPartition, long> positions = GetPositionMap(consumer, "_positions");
            long before = positions[s_partition0];

            await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(12);
            await Assert.That(positions[s_partition0]).IsEqualTo(before);
        });
    }

    [Test]
    [Arguments(SeekKind.Offset, 42L)]
    [Arguments(SeekKind.Beginning, TopicPartitionTimestamp.Earliest)]
    [Arguments(SeekKind.End, TopicPartitionTimestamp.Latest)]
    public async Task CallbackSeek_OfRetainedPartition_IsAppliedByTheRead(SeekKind kind, long expected)
    {
        await using CallbackHarness harness = await CreateReadingHarnessAsync(async (consumer, pending) =>
        {
            int generation = pending.HeaderGeneration;
            switch (kind)
            {
                case SeekKind.Offset:
                    consumer.Seek(new TopicPartitionOffset(s_partition0.Topic, s_partition0.Partition, 42));
                    break;
                case SeekKind.Beginning:
                    consumer.SeekToBeginning(s_partition0);
                    break;
                default:
                    consumer.SeekToEnd(s_partition0);
                    break;
            }

            // The queue and the fetch in use belong to the read.
            await Assert.That(GetQueuedFetches(consumer)).Count().IsEqualTo(1);
            await Assert.That(pending.HeaderGeneration).IsEqualTo(generation);
            await Assert.That(consumer.GetRawPosition(s_partition0)).IsEqualTo(expected);

            // Progress of the old records that the read writes now does not replace the seek.
            InvokePrivate(consumer, "FlushConsumedPositions", pending);
            await Assert.That(GetPositionMap(consumer, "_positions")[s_partition0]).IsEqualTo(expected);
        });

        InvokePrivate(harness.Consumer, "RecoverAndClearFetchBufferForPendingCoordinatorRevocations");

        await Assert.That(GetQueuedFetches(harness.Consumer)).IsEmpty();
        await Assert.That(GetPositionMap(harness.Consumer, "_fetchPositions")[s_partition0]).IsEqualTo(expected);
        await Assert.That(harness.Consumer.GetRawPosition(s_partition0)).IsEqualTo(expected);
    }

    [Test]
    public async Task CallbackSeek_ThenApplicationSeek_KeepsTheApplicationSeek()
    {
        await using CallbackHarness harness = await CreateReadingHarnessAsync((consumer, _) =>
        {
            consumer.Seek(new TopicPartitionOffset(s_partition0.Topic, s_partition0.Partition, 42));
            return Task.CompletedTask;
        });

        harness.Consumer.Seek(new TopicPartitionOffset(s_partition0.Topic, s_partition0.Partition, 77));
        InvokePrivate(harness.Consumer, "RecoverAndClearFetchBufferForPendingCoordinatorRevocations");

        await Assert.That(harness.Consumer.GetPosition(s_partition0)).IsEqualTo(77);
        await Assert.That(GetPositionMap(harness.Consumer, "_fetchPositions")[s_partition0]).IsEqualTo(77);
    }

    /// <summary>
    /// Reads offsets 10 and 11 of partition 0, then delivers OnPartitionsAssigned for partition 1
    /// and runs <paramref name="callback"/> in it, with offset 11 still in process.
    /// </summary>
    private static async Task<CallbackHarness> CreateReadingHarnessAsync(
        Func<KafkaConsumer<string, string>, PendingFetchData, Task> callback)
    {
        var listener = new CallbackListener();
        CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener,
            AssignedResponse(1, 0),
            AssignedResponse(2, 0, 1));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        typeof(KafkaConsumer<string, string>)
            .GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(consumer, true);

        var pending = PendingFetchData.Create(
            s_partition0.Topic,
            s_partition0.Partition,
            [
                new RecordBatch
                {
                    BaseOffset = 10,
                    LastOffsetDelta = 3,
                    Records = Enumerable.Range(0, 4)
                        .Select(static delta => new Record
                        {
                            OffsetDelta = delta,
                            IsKeyNull = true,
                            Value = Encoding.UTF8.GetBytes($"value-{delta}")
                        })
                        .ToArray()
                }
            ]);
        InvokePrivate(consumer, "EnqueuePendingFetch", pending);
        for (long offset = 10; offset <= 11; offset++)
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(10));
            await Assert.That(result!.Value.Offset).IsEqualTo(offset);
        }

        // The coordinator logs a listener's exception, so a failed assertion is carried out here.
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.OnAssignedAsync = async _ =>
        {
            try
            {
                await callback(consumer, pending);
                completed.TrySetResult();
            }
            catch (Exception exception)
            {
                completed.TrySetException(exception);
            }
        };
        await harness.HeartbeatAsync();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return harness;
    }

    private static Queue<PendingFetchData> GetQueuedFetches(KafkaConsumer<string, string> consumer)
    {
        return (Queue<PendingFetchData>)typeof(KafkaConsumer<string, string>)
            .GetField("_pendingFetches", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
    }

    private static ConcurrentDictionary<TopicPartition, long> GetPositionMap(
        KafkaConsumer<string, string> consumer,
        string field)
    {
        return (ConcurrentDictionary<TopicPartition, long>)typeof(KafkaConsumer<string, string>)
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
    }

    private static void InvokePrivate(KafkaConsumer<string, string> consumer, string method, params object[] arguments)
    {
        typeof(KafkaConsumer<string, string>)
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, arguments);
    }
}
