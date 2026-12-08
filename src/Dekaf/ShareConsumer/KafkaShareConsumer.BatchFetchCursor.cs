using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.ShareConsumer;

// PollBatchesAsync can stop inside a fetch: the application leaves the loop, cancels, or gets a record that
// cannot be deserialized. The fetch then stays detached and the next poll continues at the cursor, instead of
// leaving the unread records locked. These costs are per stopped poll, not per batch.
internal sealed partial class KafkaShareConsumer<TKey, TValue>
{
    // Keeps the responses for the next poll. Close and Unsubscribe release what was not delivered, so a
    // consumer that already stopped must not detach another fetch, even if it subscribed again: a pending
    // release stays set until the next poll waits for it.
    private void DetachFetchAt(
        List<Task<ShareFetchBrokerResult>> fetchTasks, ShareFetchBrokerResult[] fetchResults, BatchFetchCursor cursor)
    {
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _disposed) != 0
            || _subscriptionSnapshot.Count == 0 || _pendingReleaseTask is not null
            // An enumerator that is disposed late must not replace the fetch of a newer poll.
            || _detachedFetch is not null)
        {
            return;
        }

        _detachedFetch = new DetachedShareFetch(fetchTasks, null, 0)
        {
            Results = fetchResults,
            BatchCursor = cursor
        };
    }

    // A fetch that was read to its end is not kept, so the next poll sends its outcomes with a new fetch
    // instead of in a separate request.
    private void DetachUnreadFetch(
        List<Task<ShareFetchBrokerResult>> fetchTasks, ShareFetchBrokerResult[] fetchResults, BatchFetchCursor cursor)
    {
        if (cursor.UnreportedFailure is not null || HasAcquiredRecordsFrom(fetchResults, cursor))
        {
            DetachFetchAt(fetchTasks, fetchResults, cursor);
        }
    }

    private static bool HasAcquiredRecordsFrom(ShareFetchBrokerResult[] fetchResults, BatchFetchCursor cursor)
    {
        for (int brokerIndex = cursor.BrokerIndex; brokerIndex < fetchResults.Length; brokerIndex++)
        {
            ShareFetchResponse? response = fetchResults[brokerIndex].Response;
            if (response is null || response.ErrorCode != ErrorCode.None)
            {
                continue;
            }

            for (int topicIndex = cursor.BrokerIndex == brokerIndex ? cursor.TopicIndex : 0;
                topicIndex < response.Responses.Count; topicIndex++)
            {
                IReadOnlyList<ShareFetchResponsePartition> partitions = response.Responses[topicIndex].Partitions;
                for (int partitionIndex = cursor.IsAt(brokerIndex, topicIndex) ? cursor.PartitionIndex : 0;
                    partitionIndex < partitions.Count; partitionIndex++)
                {
                    ShareFetchResponsePartition partition = partitions[partitionIndex];
                    if (partition.ErrorCode != ErrorCode.None || partition.AcquiredRecords.Count == 0)
                    {
                        continue;
                    }

                    if (!cursor.IsAt(brokerIndex, topicIndex, partitionIndex))
                    {
                        return true;
                    }

                    // After a record that was cut short the gap offset no longer tells what was read.
                    bool unread = cursor.NextGapOffset == long.MaxValue
                        ? cursor.BatchByteOffset < partition.RecordBytes.Length
                        : cursor.NextGapOffset <= partition.AcquiredRecords[partition.AcquiredRecords.Count - 1].LastOffset;
                    if (unread)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Where the next poll continues in a fetch. The producer batch is decoded again from the response,
    /// because the batch delivered before the failure owns the decoded one.
    /// </summary>
    private sealed record BatchFetchCursor(
        int BrokerIndex, int TopicIndex, int PartitionIndex,
        int BatchByteOffset, BatchParserPosition Position, long NextGapOffset, int GapRangeIndex)
    {
        /// <summary>
        /// The failure that ended the last batch, when the application left the loop before it was thrown.
        /// The next poll throws it before it continues.
        /// </summary>
        internal RecordDeserializationException? UnreportedFailure
        {
            get; init;
        }

        /// <summary>The position after a batch, and after the failed record that ended it.</summary>
        internal static BatchFetchCursor After(
            int brokerIndex, int topicIndex, int partitionIndex, int batchByteOffset, int batchRecordCount,
            int nextBatchByteOffset, long nextGapOffset, int gapRangeIndex, BatchDeserializationFailure? failure)
        {
            // A failed last record leaves nothing of its batch to decode again.
            bool batchParsed = failure is null || failure.Next.ParsedCount == batchRecordCount;
            return new BatchFetchCursor(brokerIndex, topicIndex, partitionIndex,
                batchParsed ? nextBatchByteOffset : batchByteOffset,
                batchParsed ? BatchParserPosition.Start : failure!.Next, nextGapOffset, gapRangeIndex);
        }

        internal bool IsAt(int brokerIndex, int topicIndex)
        {
            return BrokerIndex == brokerIndex && TopicIndex == topicIndex;
        }

        internal bool IsAt(int brokerIndex, int topicIndex, int partitionIndex)
        {
            return IsAt(brokerIndex, topicIndex) && PartitionIndex == partitionIndex;
        }
    }
}
