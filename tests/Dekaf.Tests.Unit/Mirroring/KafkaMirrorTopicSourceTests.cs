using Dekaf.Consumer;
using Dekaf.Mirroring;
using NSubstitute;

namespace Dekaf.Tests.Unit.Mirroring;

public sealed class KafkaMirrorTopicSourceTests
{
    private const string Topic = "a.checkpoints.internal";

    [Test]
    public async Task ReadUntilEnds_CompletesByPosition_WhileOtherPartitionsKeepReturningRecords()
    {
        // Partition 0 ends in a transaction marker at offset 4, so no record has offset end - 1.
        // Partition 1 keeps receiving writes past its captured end, so polls never come back empty.
        var consumer = new FakeConsumer();
        consumer.Enqueue(0, 0, 1, 2, 3);
        consumer.MarkerAfter(0, lastRecord: 3, position: 5);
        consumer.InfiniteFrom(1, firstOffset: 0);
        var pending = new Dictionary<TopicPartition, long>
        {
            [new TopicPartition(Topic, 0)] = 5,
            [new TopicPartition(Topic, 1)] = 3,
        };
        var records = new List<MirrorTopicRecord>();

        await KafkaMirrorTopicSource.ReadUntilEndsAsync(consumer.Consumer, Topic, pending, records, CancellationToken.None);

        await Assert.That(pending).IsEmpty();
        await Assert.That(records.Where(r => r.Partition == 0).Select(r => r.Offset)).IsEquivalentTo(new long[] { 0, 1, 2, 3 });
        await Assert.That(records.Where(r => r.Partition == 1).Select(r => r.Offset)).IsEquivalentTo(new long[] { 0, 1, 2 });
        await Assert.That(consumer.Paused).IsEquivalentTo(new[] { new TopicPartition(Topic, 0), new TopicPartition(Topic, 1) });
    }

    [Test]
    public async Task ReadUntilEnds_CompletesOnARecordPastTheCapturedEnd()
    {
        // Compaction removed offset 2; offset 3 was written after the end was captured.
        var consumer = new FakeConsumer();
        consumer.Enqueue(0, 0, 1, 3);
        var pending = new Dictionary<TopicPartition, long> { [new TopicPartition(Topic, 0)] = 3 };
        var records = new List<MirrorTopicRecord>();

        await KafkaMirrorTopicSource.ReadUntilEndsAsync(consumer.Consumer, Topic, pending, records, CancellationToken.None);

        await Assert.That(records.Select(r => r.Offset)).IsEquivalentTo(new long[] { 0, 1 });
        await Assert.That(consumer.Paused).IsEquivalentTo(new[] { new TopicPartition(Topic, 0) });
    }

    private sealed class FakeConsumer
    {
        private const int MaxPolls = 1_000;

        private readonly Queue<(int Partition, long Offset)> _queued = new();
        private readonly Dictionary<int, long> _positions = [];
        private readonly Dictionary<int, (long LastRecord, long Position)> _markers = [];
        private int? _infinitePartition;
        private long _infiniteNext;
        private int _polls;

        public FakeConsumer()
        {
            Consumer = Substitute.For<IKafkaConsumer<byte[]?, byte[]?>>();
            Consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(_ => new ValueTask<ConsumeResult<byte[]?, byte[]?>?>(Next()));
            IConsumerPositions positions = Substitute.For<IConsumerPositions>();
            positions.GetPosition(Arg.Any<TopicPartition>())
                .Returns(call => _positions.TryGetValue(call.Arg<TopicPartition>().Partition, out long position) ? position : null);
            Consumer.Positions.Returns(positions);
            IConsumerPartitions partitions = Substitute.For<IConsumerPartitions>();
            partitions.When(p => p.Pause(Arg.Any<TopicPartition[]>()))
                .Do(call => Paused.AddRange(call.Arg<TopicPartition[]>()));
            Consumer.Partitions.Returns(partitions);
        }

        public IKafkaConsumer<byte[]?, byte[]?> Consumer
        {
            get;
        }

        public List<TopicPartition> Paused
        {
            get;
        } = [];

        public void Enqueue(int partition, params long[] offsets)
        {
            foreach (long offset in offsets)
            {
                _queued.Enqueue((partition, offset));
            }
        }

        public void MarkerAfter(int partition, long lastRecord, long position)
        {
            _markers[partition] = (lastRecord, position);
        }

        public void InfiniteFrom(int partition, long firstOffset)
        {
            _infinitePartition = partition;
            _infiniteNext = firstOffset;
        }

        private ConsumeResult<byte[]?, byte[]?>? Next()
        {
            if (++_polls > MaxPolls)
            {
                throw new InvalidOperationException("The read did not complete.");
            }

            // Alternate between the queued records and the partition that keeps receiving writes.
            bool infiniteActive = _infinitePartition is { } infinite && !Paused.Contains(new TopicPartition(Topic, infinite));
            if (_queued.Count > 0 && (!infiniteActive || _polls % 2 == 1))
            {
                (int partition, long offset) = _queued.Dequeue();
                return Result(partition, offset);
            }

            if (infiniteActive)
            {
                return Result(_infinitePartition!.Value, _infiniteNext++);
            }

            return null;
        }

        private ConsumeResult<byte[]?, byte[]?> Result(int partition, long offset)
        {
            _positions[partition] = _markers.TryGetValue(partition, out (long LastRecord, long Position) marker) && marker.LastRecord == offset
                ? marker.Position
                : offset + 1;
            return new ConsumeResult<byte[]?, byte[]?>(
                Topic,
                partition,
                offset,
                keyData: ReadOnlyMemory<byte>.Empty,
                isKeyNull: true,
                valueData: ReadOnlyMemory<byte>.Empty,
                isValueNull: true,
                headers: null,
                timestampMs: 0,
                timestampType: TimestampType.CreateTime,
                leaderEpoch: null,
                keyDeserializer: null,
                valueDeserializer: null);
        }
    }
}
