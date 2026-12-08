using Dekaf.Errors;

namespace Dekaf.Metadata;

/// <summary>
/// Brokers answered that a topic does not exist for as long as the caller was willing to wait.
/// Distinguishes a missing topic from an unreachable cluster inside the client; the producer
/// translates it to its own exception types. Not retriable: the wait was the retry.
/// </summary>
internal sealed class MissingTopicException(string topic)
    : KafkaException(
        Protocol.ErrorCode.UnknownTopicOrPartition,
        $"Brokers reported that topic '{topic}' does not exist.",
        isRetriable: false);
