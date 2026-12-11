using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.ShareConsumer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Compares the share-consumer acknowledgement range tracker against a
/// per-offset dictionary baseline for a contiguous poll result, and measures a
/// reused tracker acknowledging each record explicitly in delivery order.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 1, iterationCount: 3)]
public class AcknowledgementTrackerBenchmarks
{
    private readonly AcknowledgementTracker _explicitTracker = new();
    private TopicPartition _topicPartition;

    [Params(100, 1_000, 10_000)]
    public int RecordCount
    {
        get; set;
    }

    [GlobalSetup]
    public void Setup()
    {
        _topicPartition = new TopicPartition("bench-topic", 0);
    }

    [Benchmark]
    public int RangeTracker_TrackAndFlush()
    {
        var tracker = new AcknowledgementTracker();

        tracker.TrackDeliveredRecords(_topicPartition, 0, RecordCount - 1);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        return result[_topicPartition][0].OffsetCount;
    }

    // Steady state of an explicit-mode consumer: one Acknowledge per record, one flush per poll.
    [Benchmark]
    public int RangeTracker_ExplicitAcknowledgeAndFlush()
    {
        AcknowledgementTracker tracker = _explicitTracker;
        for (long offset = 0; offset < RecordCount; offset++)
        {
            tracker.Acknowledge(_topicPartition, offset, AcknowledgeType.Accept, requireTracked: false);
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        return result[_topicPartition][0].OffsetCount;
    }

    [Benchmark(Baseline = true)]
    public int DictionaryPerOffset_TrackAndFlush()
    {
        var tracker = new DictionaryAcknowledgementTracker();

        tracker.TrackDeliveredRecords(_topicPartition, 0, RecordCount - 1);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = tracker.Flush();

        return result[_topicPartition][0].OffsetCount;
    }

    private sealed class DictionaryAcknowledgementTracker
    {
        private readonly Dictionary<TopicPartition, Dictionary<long, AcknowledgeType>> _pendingAcks = [];

        internal void TrackDeliveredRecords(TopicPartition topicPartition, long firstOffset, long lastOffset)
        {
            int capacity = checked((int)(lastOffset - firstOffset + 1));
            Dictionary<long, AcknowledgeType> partitionAcks = GetOrAddPartition(topicPartition, capacity);
            for (long offset = firstOffset; offset <= lastOffset; offset++)
            {
                partitionAcks[offset] = AcknowledgeType.Accept;
            }
        }

        internal Dictionary<TopicPartition, List<AcknowledgementBatchData>> Flush()
        {
            var result = new Dictionary<TopicPartition, List<AcknowledgementBatchData>>(_pendingAcks.Count);

            foreach ((TopicPartition topicPartition, Dictionary<long, AcknowledgeType> partitionAcks) in _pendingAcks)
            {
                result[topicPartition] = BuildBatches(partitionAcks);
            }

            _pendingAcks.Clear();
            return result;
        }

        private Dictionary<long, AcknowledgeType> GetOrAddPartition(TopicPartition topicPartition, int capacity)
        {
            if (_pendingAcks.TryGetValue(topicPartition, out Dictionary<long, AcknowledgeType>? partitionAcks))
            {
                return partitionAcks;
            }

            partitionAcks = new Dictionary<long, AcknowledgeType>(capacity);
            _pendingAcks[topicPartition] = partitionAcks;
            return partitionAcks;
        }

        private static List<AcknowledgementBatchData> BuildBatches(
            Dictionary<long, AcknowledgeType> partitionAcks)
        {
            if (partitionAcks.Count == 0)
            {
                return [];
            }

            long[] offsets = partitionAcks.Keys.ToArray();
            Array.Sort(offsets);

            List<AcknowledgementBatchData> batches = [];
            long runStart = offsets[0];
            long previousOffset = runStart;
            List<byte> runTypes = [(byte)partitionAcks[runStart]];

            for (int i = 1; i < offsets.Length; i++)
            {
                long offset = offsets[i];
                if (offset == previousOffset + 1)
                {
                    runTypes.Add((byte)partitionAcks[offset]);
                }
                else
                {
                    batches.Add(new AcknowledgementBatchData(runStart, previousOffset, runTypes.ToArray()));
                    runStart = offset;
                    runTypes = [(byte)partitionAcks[offset]];
                }

                previousOffset = offset;
            }

            batches.Add(new AcknowledgementBatchData(runStart, previousOffset, runTypes.ToArray()));
            return batches;
        }
    }
}
