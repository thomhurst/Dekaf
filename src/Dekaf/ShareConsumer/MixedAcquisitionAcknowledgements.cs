using Dekaf.Metadata;

namespace Dekaf.ShareConsumer;

// Only a flush spanning multiple incarnations of the same named partition needs
// this additional state. Broker request maps still contain one list per partition.
internal sealed class MixedAcquisitionAcknowledgements(Dictionary<TopicPartition, List<AcknowledgementBatchData>> primary)
    : Dictionary<TopicPartition, List<AcknowledgementBatchData>>(primary)
{
    internal readonly List<(TopicPartition Partition, AcquisitionBatches Batches)> Additional = [];
    internal readonly List<ShareAcknowledgementCommitResult> Outcomes = [];
    internal Exception? FirstError;

    // Select one routable incarnation per name and partition from precisely the
    // snapshot used for this request. Missing metadata gets another chance on refresh.
    internal void SelectCurrent(ClusterMetadataSnapshot snapshot,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> routes,
        Action<TopicPartition, AcquisitionBatches>? discard = null)
    {
        for (int index = Additional.Count - 1; index >= 0; index--)
        {
            (TopicPartition partition, AcquisitionBatches other) = Additional[index];
            if (!snapshot.Topics.TryGetValue(partition.Topic, out TopicInfo? current) || current.TopicId == Guid.Empty)
            {
                continue;
            }

            if (other.AcquisitionTopic?.TopicId == current.TopicId)
            {
                var primary = (AcquisitionBatches)this[partition];
                this[partition] = other;
                routes[partition] = other;
                other = primary;
            }

            discard?.Invoke(partition, other);
            Additional.RemoveAt(index);
        }
    }

    internal static void Add(ref Dictionary<TopicPartition, List<AcknowledgementBatchData>> window,
        TopicPartition partition, AcquisitionBatches batches)
    {
        if (window.TryAdd(partition, batches))
        {
            return;
        }

        if (window is not MixedAcquisitionAcknowledgements mixed)
        {
            mixed = new MixedAcquisitionAcknowledgements(window);
            window = mixed;
        }

        // Keep a known acquisition in the route map so missing metadata goes
        // through the normal refresh path, even for caller-constructed records.
        var existing = (AcquisitionBatches)mixed[partition];
        if (existing.AcquisitionTopic is null)
        {
            mixed[partition] = batches;
            batches = existing;
        }

        mixed.Additional.Add((partition, batches));
    }
}
