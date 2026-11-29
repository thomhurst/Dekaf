using Dekaf.Admin;
using Dekaf.Errors;

namespace Dekaf.Testing;

public sealed partial class InMemoryAdminClient : ITopicReadinessAdminClient
{
    // In-memory topics have a leader for every partition as soon as they exist, so readiness is
    // existence. The poll interval only matters for a topic another caller creates during the wait.
    private static readonly TimeSpan s_topicReadinessPollInterval = TimeSpan.FromMilliseconds(5);

    /// <inheritdoc />
    public async ValueTask WaitForTopicsAsync(
        IEnumerable<string> topicNames,
        WaitForTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicNames);
        int timeoutMs = options?.TimeoutMs ?? WaitForTopicsOptions.DefaultTimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs, nameof(options));
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        string[] names = topicNames.Distinct(StringComparer.Ordinal).ToArray();
        ValidateNames(names, nameof(topicNames), requireDistinct: false);
        if (names.Length == 0)
        {
            return;
        }

        // Zero is an already-expired deadline, as in AdminClient.
        if (timeoutMs == 0)
        {
            throw new KafkaTimeoutException(TimeoutKind.Api, TimeSpan.Zero, TimeSpan.Zero,
                $"{nameof(WaitForTopicsAsync)} timed out after 0 ms.");
        }

        string? missingTopic = null;
        try
        {
            await ExecuteWithTimeoutAsync(async token =>
            {
                await ApplyAdminFaultAsync(token).ConfigureAwait(false);
                while ((missingTopic = FindMissingTopic(names)) is not null)
                {
                    await Task.Delay(s_topicReadinessPollInterval, token).ConfigureAwait(false);
                }

                return true;
            }, timeoutMs, nameof(WaitForTopicsAsync), cancellationToken).ConfigureAwait(false);
        }
        catch (KafkaTimeoutException timeout) when (missingTopic is not null)
        {
            // Name the topic that was not ready, as AdminClient does.
            var reason = new KafkaException(Protocol.ErrorCode.UnknownTopicOrPartition,
                $"Topic '{missingTopic}' is not in cluster metadata yet.");
            throw new KafkaTimeoutException(timeout.TimeoutKind, timeout.Elapsed, timeout.Configured,
                $"{nameof(WaitForTopicsAsync)} did not complete within {timeoutMs}ms: {reason.Message}",
                reason);
        }
    }

    private string? FindMissingTopic(string[] names)
    {
        foreach (string name in names)
        {
            if (!_cluster.TryGetTopicPartitionCount(name, out _))
            {
                return name;
            }
        }

        return null;
    }
}
