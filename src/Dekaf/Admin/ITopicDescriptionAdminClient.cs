namespace Dekaf.Admin;

/// <summary>
/// Optional admin-client capability for describing topics by name with per-call options.
/// </summary>
/// <remarks>
/// Dekaf's built-in and in-memory admin clients implement this interface. Custom
/// <see cref="IAdminClient"/> implementations can implement it to support the options overload in
/// <see cref="AdminClientTopicDescriptionExtensions"/>.
/// </remarks>
public interface ITopicDescriptionAdminClient
{
    /// <summary>
    /// Describes topics by name.
    /// </summary>
    /// <param name="topicNames">The topic names to describe.</param>
    /// <param name="options">Describe options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Descriptions keyed by topic name. A topic the broker reports with an error, such as
    /// <see cref="Protocol.ErrorCode.UnknownTopicOrPartition"/> for a missing topic or
    /// <see cref="Protocol.ErrorCode.InvalidTopicException"/> for an invalid name, carries that
    /// error in <see cref="TopicDescription.ErrorCode"/>.
    /// </returns>
    ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicsAsync(
        IEnumerable<string> topicNames,
        DescribeTopicsOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Options for describing topics by name.
/// </summary>
public sealed class DescribeTopicsOptions
{
    /// <summary>
    /// Whether the metadata request may ask the broker to create a missing topic. Null uses the
    /// client's metadata setting. Set <see langword="false"/> to describe without creating topics,
    /// even when the broker has <c>auto.create.topics.enable</c> set.
    /// </summary>
    public bool? AllowAutoTopicCreation
    {
        get; init;
    }
}

/// <summary>
/// Topic description options for <see cref="IAdminClient"/>.
/// </summary>
public static class AdminClientTopicDescriptionExtensions
{
    /// <summary>
    /// Describes topics by name with per-call options.
    /// </summary>
    /// <param name="adminClient">The admin client.</param>
    /// <param name="topicNames">The topic names to describe.</param>
    /// <param name="options">Describe options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="NotSupportedException">
    /// The admin client does not implement <see cref="ITopicDescriptionAdminClient"/>.
    /// </exception>
    public static ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicsAsync(
        this IAdminClient adminClient,
        IEnumerable<string> topicNames,
        DescribeTopicsOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adminClient);
        return adminClient is ITopicDescriptionAdminClient description
            ? description.DescribeTopicsAsync(topicNames, options, cancellationToken)
            : throw new NotSupportedException(
                $"Admin client type '{adminClient.GetType().FullName}' does not support topic description options.");
    }
}
