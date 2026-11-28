namespace Dekaf.Admin;

/// <summary>
/// Optional admin-client capability for waiting until existing topics are usable.
/// </summary>
/// <remarks>
/// Dekaf's built-in and in-memory admin clients implement this interface. Custom
/// <see cref="IAdminClient"/> implementations can implement it to support
/// <see cref="AdminClientTopicReadinessExtensions.WaitForTopicsAsync"/>.
/// </remarks>
public interface ITopicReadinessAdminClient
{
    /// <summary>
    /// Waits until every named topic appears in cluster metadata with a leader for every partition.
    /// </summary>
    /// <remarks>
    /// The wait is read-only: it never creates a topic and never asks the broker to auto-create one.
    /// It suits a caller that lost a concurrent <see cref="IAdminClient.CreateTopicsAsync"/> race
    /// (<c>TopicAlreadyExists</c>) and must inspect the topic another client created.
    /// </remarks>
    /// <param name="topicNames">The topic names to wait for. Duplicates are waited for once; an empty sequence returns immediately.</param>
    /// <param name="options">Wait options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="Errors.KafkaTimeoutException">A topic was not ready within <see cref="WaitForTopicsOptions.TimeoutMs"/>.</exception>
    /// <exception cref="Errors.KafkaException">Metadata reported a non-retriable error for a topic, such as an authorization failure.</exception>
    ValueTask WaitForTopicsAsync(
        IEnumerable<string> topicNames,
        WaitForTopicsOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Options for <see cref="ITopicReadinessAdminClient.WaitForTopicsAsync"/>.
/// </summary>
public sealed class WaitForTopicsOptions
{
    /// <summary>The default <see cref="TimeoutMs"/>: 30 seconds.</summary>
    public const int DefaultTimeoutMs = 30000;

    /// <summary>
    /// The longest time to wait, in milliseconds, for every topic to become ready. Zero is an
    /// already-expired deadline, as for other admin timeouts. Default is <see cref="DefaultTimeoutMs"/>.
    /// </summary>
    public int TimeoutMs
    {
        get; init;
    } = DefaultTimeoutMs;
}

/// <summary>
/// Topic readiness operations for <see cref="IAdminClient"/>.
/// </summary>
public static class AdminClientTopicReadinessExtensions
{
    /// <summary>
    /// Waits until every named topic appears in cluster metadata with a leader for every partition,
    /// without creating a topic or permitting broker automatic topic creation.
    /// </summary>
    /// <param name="adminClient">The admin client.</param>
    /// <param name="topicNames">The topic names to wait for.</param>
    /// <param name="options">Wait options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="NotSupportedException">
    /// The admin client does not implement <see cref="ITopicReadinessAdminClient"/>.
    /// </exception>
    public static ValueTask WaitForTopicsAsync(
        this IAdminClient adminClient,
        IEnumerable<string> topicNames,
        WaitForTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adminClient);

        return adminClient is ITopicReadinessAdminClient readinessClient
            ? readinessClient.WaitForTopicsAsync(topicNames, options, cancellationToken)
            : throw new NotSupportedException(
                $"Admin client type '{adminClient.GetType().FullName}' does not support waiting for topics.");
    }
}
