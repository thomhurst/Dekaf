namespace Dekaf.Consumer;

internal static class SubscriptionGroupValidator
{
    /// <summary>
    /// A subscription gets its partitions from the consumer group, so without one it never returns a record.
    /// </summary>
    internal static void ThrowIfNoGroup(string? groupId)
    {
        if (string.IsNullOrEmpty(groupId))
        {
            throw new InvalidOperationException(
                "Subscribing to topics requires a consumer group ID. Configure one with ConsumerBuilder.WithGroupId(...), " +
                "or use Partitions.Assign(...) to read partitions without a group.");
        }
    }
}
