using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Testing;

public sealed partial class InMemoryConsumer<TKey, TValue>
{
    // Seeks to the beginning (-2) or end (-1) that no read has resolved yet. The real consumer knows
    // their offset only after the next fetch, so until then there is nothing to commit. Written under
    // _gate. Any other reposition of the partition removes the entry.
    private readonly Dictionary<TopicPartition, long> _unresolvedSeeks = [];

    /// <summary>
    /// Records a seek whose offset the next read of the partition resolves and stores. Other negative
    /// offsets are out of range, so the next read applies AutoOffsetReset, which stores nothing.
    /// </summary>
    private void StageUnresolvedSeekUnderLock(TopicPartition partition, long offset)
    {
        if (offset is TopicPartitionTimestamp.Earliest or TopicPartitionTimestamp.Latest)
        {
            _unresolvedSeeks[partition] = offset;
        }

        // The seek replaces the position that an earlier stored offset came from.
        if (_options.EnableAutoOffsetStore && _storedOffsets.Remove(partition))
        {
            _storedOffsetsVersion++;
        }
    }
}
