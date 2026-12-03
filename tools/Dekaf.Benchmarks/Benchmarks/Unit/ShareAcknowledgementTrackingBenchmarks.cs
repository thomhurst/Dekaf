using BenchmarkDotNet.Attributes;
using Dekaf.ShareConsumer;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser]
public class ShareAcknowledgementTrackingBenchmarks
{
    private readonly TopicPartition _partition = new("topic", 0);
    private readonly Metadata.TopicInfo _topic = new() { Name = "topic", TopicId = Guid.NewGuid(), Partitions = [] };
    private AcknowledgementTracker _tracker = null!;
    private long _offset;
    private AcknowledgementTracker _flushTracker = null!;

    [GlobalSetup]
    public void Setup()
    {
        _tracker = new AcknowledgementTracker();
        _flushTracker = new AcknowledgementTracker();
        _tracker.TrackDeliveredRecords(_partition, 0, 0, _topic);
        _tracker.Acknowledge(_partition, 0, AcknowledgeType.Accept, acquisitionTopic: _topic);
    }

    [Benchmark]
    public bool TrackDelivery()
    {
        long offset = ++_offset;
        _tracker.TrackDeliveredRecords(_partition, offset, offset, _topic);
        return _tracker.HasPending;
    }

    [Benchmark]
    public bool UpdateExplicit()
    {
        _tracker.Acknowledge(_partition, 0, AcknowledgeType.Accept, acquisitionTopic: _topic);
        return _tracker.HasPending;
    }

    [Benchmark]
    public int FlushReusedBatch()
    {
        _flushTracker.TrackDeliveredRecords(_partition, 0, 999);
        return _flushTracker.Flush()[_partition][0].AcknowledgeTypes.Length;
    }

    [Benchmark]
    public int RequeuePollAcknowledgements()
    {
        _flushTracker.TrackDeliveredRecords(_partition, 0, 0, _topic);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> batches = _flushTracker.FlushForPoll();
        _flushTracker.RequeueAcks(batches);
        _flushTracker.ReturnPollBatches(batches);
        return _flushTracker.Flush().Count;
    }

    [Benchmark]
    public int FlushBatch()
    {
        var tracker = new AcknowledgementTracker();
        tracker.TrackDeliveredRecords(_partition, 0, 999);
        return tracker.Flush()[_partition][0].AcknowledgeTypes.Length;
    }
}
