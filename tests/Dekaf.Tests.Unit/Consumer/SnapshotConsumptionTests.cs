using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class SnapshotConsumptionTests
{
    private static readonly TopicPartition s_partition0 = new("orders", 0);
    private static readonly TopicPartition s_partition1 = new("orders", 1);

    [Test]
    public async Task SnapshotState_CompletesOnlyAfterEveryCapturedPartition()
    {
        var state = new SnapshotConsumeState(new Dictionary<TopicPartition, long>
        {
            [s_partition0] = 10,
            [s_partition1] = 20
        });

        await Assert.That(state.IsComplete).IsFalse();
        await Assert.That(state.Complete(s_partition0)).IsTrue();
        await Assert.That(state.Complete(s_partition0)).IsFalse();
        await Assert.That(state.IsComplete).IsFalse();
        await Assert.That(state.Complete(s_partition1)).IsTrue();
        await Assert.That(state.IsComplete).IsTrue();
    }

    [Test]
    public async Task SnapshotState_EndMarkerRequiresCapturedVisibleEndAndQueuesOnce()
    {
        var state = new SnapshotConsumeState(new Dictionary<TopicPartition, long>
        {
            [s_partition0] = 42
        });

        bool beforeBound = state.TryQueueEndMarker(s_partition0, 41, out long beforeEnd);
        bool atBound = state.TryQueueEndMarker(s_partition0, 42, out long end);
        bool duplicate = state.TryQueueEndMarker(s_partition0, 100, out _);

        await Assert.That(beforeBound).IsFalse();
        await Assert.That(beforeEnd).IsEqualTo(42L);
        await Assert.That(atBound).IsTrue();
        await Assert.That(end).IsEqualTo(42L);
        await Assert.That(duplicate).IsFalse();
    }

    [Test]
    public async Task SnapshotState_AssignmentChangeIsDetected()
    {
        var assignment = new HashSet<TopicPartition> { s_partition0 };
        var paused = new HashSet<TopicPartition>();
        var state = new SnapshotConsumeState(new Dictionary<TopicPartition, long>
        {
            [s_partition0] = 10
        }, assignment, paused);

        await Assert.That(state.HasConsumerStateChanged(assignment, paused)).IsFalse();
        await Assert.That(state.HasConsumerStateChanged(
                new HashSet<TopicPartition> { s_partition1 },
                paused))
            .IsTrue();
    }

    [Test]
    public async Task SnapshotState_ExplicitInvalidationIsDetected()
    {
        var assignment = new HashSet<TopicPartition> { s_partition0 };
        var paused = new HashSet<TopicPartition>();
        var state = new SnapshotConsumeState(new Dictionary<TopicPartition, long>
        {
            [s_partition0] = 10
        }, assignment, paused);

        state.InvalidateConsumerState();

        await Assert.That(state.HasConsumerStateChanged(assignment, paused)).IsTrue();
    }

    [Test]
    [Arguments(RecordBatchAttributes.IsControlBatch, false)]
    [Arguments(RecordBatchAttributes.IsTransactional, true)]
    public async Task ExhaustedFilteredBatch_AdvancesConsumerPosition(
        RecordBatchAttributes attributes,
        bool includeAbortedTransaction)
    {
        const long BaseOffset = 25;
        const long ProducerId = 7;
        var batch = new RecordBatch
        {
            BaseOffset = BaseOffset,
            LastOffsetDelta = 2,
            ProducerId = ProducerId,
            Attributes = attributes,
            Records =
            [
                new Record { OffsetDelta = 0 },
                new Record { OffsetDelta = 1 },
                new Record { OffsetDelta = 2 }
            ]
        };
        AbortedTransaction[]? abortedTransactions = includeAbortedTransaction
            ? new[] { new AbortedTransaction { ProducerId = ProducerId, FirstOffset = BaseOffset } }
            : null;
        using var pending = PendingFetchData.Create(
            s_partition0.Topic,
            s_partition0.Partition,
            [batch],
            abortedTransactions);
        pending.EagerParseAll();

        await Assert.That(pending.MoveNext()).IsFalse();
        await Assert.That(pending.IsExhausted).IsTrue();

        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                OffsetCommitMode = OffsetCommitMode.Manual,
                QueuedMinMessages = 1
            },
            Serializers.String,
            Serializers.String);
        bool flushed = InvokeFlushConsumedPositions(consumer, pending);

        await Assert.That(flushed).IsTrue();
        await Assert.That(consumer.GetPosition(s_partition0)).IsEqualTo(BaseOffset + 3);
    }

    [Test]
    public async Task SnapshotEndMarker_CarriesExactCapturedBound()
    {
        using var marker = PendingFetchData.CreateSnapshotEnd("orders", 3, 123);

        await Assert.That(marker.IsSnapshotEnd).IsTrue();
        await Assert.That(marker.SnapshotEndOffset).IsEqualTo(123L);
        await Assert.That(marker.TopicPartition).IsEqualTo(new TopicPartition("orders", 3));
        await Assert.That(marker.MoveNext()).IsFalse();
    }

    [Test]
    public async Task SnapshotBound_SkipsPostBoundBatchWithoutRecordScan()
    {
        var records = new ThrowOnAccessRecordList(count: 1024);
        var batch = new RecordBatch
        {
            BaseOffset = 100,
            LastOffsetDelta = records.Count - 1,
            Records = records
        };
        using var pending = PendingFetchData.Create(
            s_partition0.Topic,
            s_partition0.Partition,
            [batch],
            stopAtOffsetExclusive: 50);
        pending.EagerParseAll();

        await Assert.That(pending.MoveNext()).IsFalse();
        await Assert.That(pending.IsExhausted).IsTrue();
    }

    [Test]
    public async Task SnapshotBound_DoesNotEagerlyParseWholePostBoundLazyBatch()
    {
        var records = LazyRecordList.Create(new byte[] { 0x02 }, count: 1024);
        var batch = new RecordBatch
        {
            BaseOffset = 100,
            LastOffsetDelta = records.Count - 1,
            Records = records
        };
        using var pending = PendingFetchData.Create(
            s_partition0.Topic,
            s_partition0.Partition,
            [batch],
            stopAtOffsetExclusive: 50);

        pending.EagerParseAll();

        await Assert.That(pending.MoveNext()).IsFalse();
        await Assert.That(pending.IsExhausted).IsTrue();
    }

    [Test]
    public async Task SnapshotBound_UsesLeaderEpochFromBoundaryBatch()
    {
        var beforeBoundary = new RecordBatch
        {
            BaseOffset = 0,
            LastOffsetDelta = 9,
            PartitionLeaderEpoch = 3,
            Records = []
        };
        var boundaryBatch = new RecordBatch
        {
            BaseOffset = 10,
            LastOffsetDelta = 9,
            PartitionLeaderEpoch = 4,
            Records = []
        };
        var trailingBatch = new RecordBatch
        {
            BaseOffset = 20,
            LastOffsetDelta = 9,
            PartitionLeaderEpoch = 5,
            Records = []
        };
        using var pending = PendingFetchData.Create(
            s_partition0.Topic,
            s_partition0.Partition,
            [beforeBoundary, boundaryBatch, trailingBatch],
            stopAtOffsetExclusive: 15);

        await Assert.That(pending.FetchEndOffsetExclusive).IsEqualTo(15L);
        await Assert.That(pending.FetchEndLeaderEpoch).IsEqualTo(4);
    }

    [Test]
    public async Task DiscardedSnapshotEndMarker_CanBeQueuedAgain()
    {
        var state = new SnapshotConsumeState(new Dictionary<TopicPartition, long>
        {
            [s_partition0] = 42
        });
        await Assert.That(state.TryQueueEndMarker(s_partition0, 42, out long endOffset)).IsTrue();

        using (PendingFetchData.CreateSnapshotEnd(
                   s_partition0.Topic,
                   s_partition0.Partition,
                   endOffset,
                   state))
        {
        }

        await Assert.That(state.TryQueueEndMarker(s_partition0, 42, out _)).IsTrue();
    }

    private static bool InvokeFlushConsumedPositions(
        KafkaConsumer<string, string> consumer,
        PendingFetchData pending)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "FlushConsumedPositions",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (bool)method.Invoke(consumer, [pending])!;
    }

    private sealed class ThrowOnAccessRecordList(int count) : IReadOnlyList<Record>
    {
        public int Count
        {
            get;
        } = count;

        public Record this[int index]
        {
            get
            {
                throw new InvalidOperationException($"Record {index} should not be inspected.");
            }
        }

        public IEnumerator<Record> GetEnumerator()
        {
            throw new InvalidOperationException("Records should not be enumerated.");
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }
}
