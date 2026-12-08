using System.Collections.Concurrent;
using System.Diagnostics;
using Dekaf.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Dekaf.Consumer;

public sealed partial class KafkaConsumer<TKey, TValue>
{
    // Why a partition is at the beginning or end marker while its offset is still looked up. The
    // reset is counted when ResolveSpecialOffsetsAsync applies the offset. A seek removes the entry,
    // because it can write the same marker. Written under _coordinatorRevokedPartitionsPendingFetchClearLock,
    // except when the partition is removed.
    private readonly ConcurrentDictionary<TopicPartition, string> _pendingOffsetResetReasons = new();

    /// <summary>
    /// Counts a reset whose position was applied. Runs per reset, never per message.
    /// </summary>
    /// <param name="partition">The partition that was repositioned.</param>
    /// <param name="reason">One of the <c>DekafDiagnostics.OffsetReset*</c> values.</param>
    /// <param name="policy">The policy that chose the position, or null when none did.</param>
    private void RecordOffsetReset(TopicPartition partition, string reason, AutoOffsetReset? policy)
    {
        if (!DekafMetrics.ConsumerOffsetResets.Enabled)
        {
            return;
        }

        TagList tags = CreatePartitionTags(partition);
        tags.Add(DekafDiagnostics.DekafOffsetResetReason, reason);
        if (policy is { } applied)
        {
            tags.Add(DekafDiagnostics.DekafOffsetResetPolicy, GetPolicyTagValue(applied));
        }

        DekafMetrics.RecordConsumerOffsetReset(tags);
    }

    private void RecordNoCommittedOffsetReset(TopicPartition partition, long offset, bool isNewPartition)
    {
        AutoOffsetReset policy = AutoOffsetResetStrategy.GetPolicy(_options, isNewPartition);
        string policyName = GetPolicyTagValue(policy);
        LogNoCommittedOffsetReset(partition.Topic, partition.Partition, offset, policyName);
        RecordOffsetReset(partition, DekafDiagnostics.OffsetResetNoCommittedOffset, policy);
    }

    private static string GetPolicyTagValue(AutoOffsetReset policy)
    {
        return policy switch
        {
            AutoOffsetReset.Earliest => "earliest",
            AutoOffsetReset.Latest => "latest",
            AutoOffsetReset.ByDuration => "by_duration",
            _ => "none"
        };
    }

    // OpenTelemetry exports the event name, which would otherwise be this method's name.
    [LoggerMessage(
        EventName = "dekaf.consumer.offset_reset.no_committed_offset",
        Level = LogLevel.Information,
        Message = "No committed offset for {Topic}-{Partition}, starting at offset {Offset} (auto.offset.reset: {Reset})")]
    private partial void LogNoCommittedOffsetReset(string topic, int partition, long offset, string reset);
}
