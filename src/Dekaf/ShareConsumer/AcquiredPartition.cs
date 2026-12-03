using Dekaf.Metadata;

namespace Dekaf.ShareConsumer;

// A single reference represents the acquired topic, or its name when no ID was
// supplied. This keeps acknowledgement and renewal dictionary entries the same size.
internal readonly record struct AcquiredPartition
{
    private readonly object _topic;
    private readonly int _partition;

    internal AcquiredPartition(TopicPartition partition, TopicInfo? topic)
    {
        _topic = (object?)topic ?? partition.Topic;
        _partition = partition.Partition;
    }

    internal TopicInfo? Topic => _topic as TopicInfo;
    internal TopicPartition Partition => new(_topic is TopicInfo info ? info.Name : (string)_topic, _partition);

    public bool Equals(AcquiredPartition other)
    {
        return _partition == other._partition && (ReferenceEquals(_topic, other._topic) ||
            (Partition == other.Partition && AcquisitionBatches.SameTopic(Topic, other.Topic)));
    }

    public override int GetHashCode()
    {
        // Different incarnations rarely coexist. Reuse the existing name/partition hash.
        return Partition.GetHashCode();
    }
}
