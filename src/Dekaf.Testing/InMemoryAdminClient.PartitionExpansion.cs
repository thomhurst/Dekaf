using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol.Messages;

namespace Dekaf.Testing;

public sealed partial class InMemoryAdminClient : IPartitionExpansionAdminClient
{
    /// <inheritdoc />
    async ValueTask IPartitionExpansionAdminClient.CreatePartitionsAsync(
        IReadOnlyDictionary<string, NewPartitions> newPartitions,
        CreatePartitionsOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(newPartitions);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        int timeoutMs = options?.TimeoutMs ?? 30000;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        // Validate and snapshot the whole batch before faults can suspend or mutations begin.
        List<CreatePartitionsTopic> topics = AdminClient.BuildPartitionExpansionTopics(newPartitions);

        await CreatePartitionsCoreAsync(topics, options?.ValidateOnly ?? false, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask CreatePartitionsCoreAsync(
        List<CreatePartitionsTopic> topics,
        bool validateOnly,
        CancellationToken cancellationToken)
    {
        if (topics.Count == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        // A controller answers for each topic, so a rejected topic does not stop the others.
        KafkaException? firstError = null;
        foreach (CreatePartitionsTopic topic in topics)
        {
            await ApplyAdminFaultAsync(cancellationToken, topic: topic.Name).ConfigureAwait(false);
            try
            {
                _cluster.CreatePartitions(topic, validateOnly);
            }
            catch (KafkaException exception)
            {
                firstError ??= exception;
            }
        }

        if (firstError is not null)
        {
            throw firstError;
        }
    }
}
