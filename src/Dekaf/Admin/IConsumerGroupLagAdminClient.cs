namespace Dekaf.Admin;

/// <summary>Optional capability for computing consumer-group lag from committed and end offsets.</summary>
/// <remarks>Implemented by Dekaf's admin clients without extending the existing IAdminClient contract.</remarks>
public interface IConsumerGroupLagAdminClient
{
    /// <summary>
    /// Reads each group's committed offsets and the matching end offsets, batched by group
    /// coordinator and by partition leader, and returns lag per partition in request order.
    /// </summary>
    ValueTask<IReadOnlyDictionary<string, ConsumerGroupLagResult>> ListConsumerGroupLagAsync(
        IReadOnlyDictionary<string, ListConsumerGroupOffsetsSpec> groupSpecs,
        ListConsumerGroupLagOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Consumer-group lag queries for IAdminClient implementations supporting the optional capability.</summary>
public static class AdminClientConsumerGroupLagExtensions
{
    /// <summary>Computes lag for selected groups and partitions.</summary>
    public static ValueTask<IReadOnlyDictionary<string, ConsumerGroupLagResult>> ListConsumerGroupLagAsync(
        this IAdminClient adminClient,
        IReadOnlyDictionary<string, ListConsumerGroupOffsetsSpec> groupSpecs,
        ListConsumerGroupLagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adminClient);
        return GetCapability(adminClient).ListConsumerGroupLagAsync(groupSpecs, options, cancellationToken);
    }

    /// <summary>Computes lag for every committed partition of each group.</summary>
    public static ValueTask<IReadOnlyDictionary<string, ConsumerGroupLagResult>> ListConsumerGroupLagAsync(
        this IAdminClient adminClient,
        IEnumerable<string> groupIds,
        ListConsumerGroupLagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adminClient);
        ArgumentNullException.ThrowIfNull(groupIds);
        IConsumerGroupLagAdminClient capability = GetCapability(adminClient);
        var allPartitions = new ListConsumerGroupOffsetsSpec();
        var groupSpecs = new Dictionary<string, ListConsumerGroupOffsetsSpec>(StringComparer.Ordinal);
        foreach (string groupId in groupIds)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
            if (groupSpecs.ContainsKey(groupId))
            {
                throw new ArgumentException($"Group '{groupId}' is duplicated.", nameof(groupIds));
            }

            groupSpecs.Add(groupId, allPartitions);
        }

        return capability.ListConsumerGroupLagAsync(groupSpecs, options, cancellationToken);
    }

    /// <summary>Computes lag for every committed partition of one group. Check the result's ErrorCode.</summary>
    public static async ValueTask<ConsumerGroupLagResult> ListConsumerGroupLagAsync(
        this IAdminClient adminClient,
        string groupId,
        ListConsumerGroupLagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adminClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        IReadOnlyDictionary<string, ConsumerGroupLagResult> results = await GetCapability(adminClient).ListConsumerGroupLagAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec>(1, StringComparer.Ordinal) { [groupId] = new() },
            options,
            cancellationToken).ConfigureAwait(false);
        return results[groupId];
    }

    private static IConsumerGroupLagAdminClient GetCapability(IAdminClient adminClient)
    {
        return adminClient as IConsumerGroupLagAdminClient
            ?? throw new NotSupportedException("This admin client does not support consumer-group lag queries.");
    }
}
