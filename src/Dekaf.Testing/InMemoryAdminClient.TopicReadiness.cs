using Dekaf.Admin;
using Dekaf.Errors;

namespace Dekaf.Testing;

public sealed partial class InMemoryAdminClient : ITopicReadinessAdminClient
{
    // In-memory topics have a leader for every partition as soon as they exist, so readiness is
    // existence. The poll interval only matters for a topic another caller creates during the wait.
    private static readonly TimeSpan TopicReadinessPollInterval = TimeSpan.FromMilliseconds(5);

    /// <inheritdoc />
    public async ValueTask WaitForTopicsAsync(
        IEnumerable<string> topicNames,
        WaitForTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicNames);
        var timeoutMs = options?.TimeoutMs ?? WaitForTopicsOptions.DefaultTimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs, nameof(options));
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var names = topicNames.Distinct(StringComparer.Ordinal).ToArray();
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

        await ExecuteWithTimeoutAsync(async token =>
        {
            await ApplyAdminFaultAsync(token).ConfigureAwait(false);
            while (!AllTopicsExist(names))
            {
                await Task.Delay(TopicReadinessPollInterval, token).ConfigureAwait(false);
            }

            return true;
        }, timeoutMs, nameof(WaitForTopicsAsync), cancellationToken).ConfigureAwait(false);
    }

    private bool AllTopicsExist(string[] names)
    {
        foreach (var name in names)
        {
            if (!_cluster.TryGetTopicPartitionCount(name, out _))
            {
                return false;
            }
        }

        return true;
    }
}
