using System.Collections.ObjectModel;
using Dekaf.Compression;
using Dekaf.Protocol;
using Dekaf.Serialization;

namespace Dekaf.Errors;

/// <summary>
/// Base exception for all Kafka-related errors.
/// </summary>
public class KafkaException : Exception
{
    private readonly bool? _isRetriableOverride;
    private bool _isFatal;

    /// <summary>
    /// Creates a new KafkaException.
    /// </summary>
    public KafkaException() : base()
    {
    }

    /// <summary>
    /// Creates a new KafkaException.
    /// </summary>
    public KafkaException(string message) : base(message)
    {
    }

    /// <summary>
    /// Creates a new KafkaException with an error code.
    /// </summary>
    public KafkaException(ErrorCode errorCode, string message) : base(message)
    {
        ErrorCode = errorCode;
    }

    private protected KafkaException(string message, bool isRetriable) : base(message)
    {
        _isRetriableOverride = isRetriable;
    }

    private protected KafkaException(string message, bool isRetriable, Exception innerException)
        : base(message, innerException)
    {
        _isRetriableOverride = isRetriable;
    }

    internal KafkaException(ErrorCode errorCode, string message, bool isRetriable) : base(message)
    {
        ErrorCode = errorCode;
        _isRetriableOverride = isRetriable;
    }

    internal KafkaException(ErrorCode errorCode, string message, bool isRetriable, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        _isRetriableOverride = isRetriable;
    }

    /// <summary>
    /// Creates a new KafkaException with an inner exception.
    /// </summary>
    public KafkaException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>
    /// Creates a new KafkaException with an error code and inner exception.
    /// </summary>
    public KafkaException(ErrorCode errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    /// <summary>
    /// The Kafka error code, if available.
    /// </summary>
    public ErrorCode? ErrorCode
    {
        get;
    }

    // Stable names from an offset request that may include topics outside the subscription.
    internal string[]? OffsetRequestTopics
    {
        get; init;
    }

    /// <summary>
    /// Whether this exception is retriable.
    /// </summary>
    public bool IsRetriable => _isRetriableOverride ?? ErrorCode?.IsRetriable() ?? false;

    /// <summary>
    /// Whether the client instance that threw this exception can no longer recover by itself:
    /// every later call on it fails too, so dispose it and create a new one. This is the
    /// equivalent of Confluent.Kafka's <c>Error.IsFatal</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a different question from <see cref="IsRetriable"/>. A non-retriable error, such as
    /// a record that is too large or a topic the client is not authorized for, fails only that
    /// call: the instance stays usable and the next call can succeed. Recreate the instance only
    /// when <see cref="IsFatal"/> is <see langword="true"/>.
    /// </para>
    /// <para>
    /// It is <see langword="true"/> for every <see cref="FatalTransactionException"/>, for the
    /// error that made a transactional producer fatal (a cluster authorization failure that a
    /// produce call or a batch reports, or a commit, abort or producer ID request that was sent
    /// and never answered within <c>max.block.ms</c>, for example), and for the exception a
    /// consumer keeps rethrowing from every consume call after its background fetch stopped: an
    /// authentication, TLS or authorization failure, a non-retriable fetch error, or repeated
    /// fetch failures. A producer that is not transactional recovers from every error by itself,
    /// so none of its exceptions is fatal.
    /// </para>
    /// </remarks>
    public bool IsFatal => Volatile.Read(ref _isFatal);

    /// <summary>
    /// Marks this exception as one that leaves the client instance unusable
    /// (<see cref="IsFatal"/>). The flag lives on the instance, so call this only on an exception
    /// created for this failure of this client, never on a shared or cached one.
    /// </summary>
    internal void MarkFatal()
    {
        Volatile.Write(ref _isFatal, true);
    }

    /// <summary>
    /// Creates the most specific exception type for a Kafka error code:
    /// <see cref="AuthorizationException"/> for authorization failures and
    /// <see cref="AuthenticationException"/> for authentication failures, otherwise a plain
    /// <see cref="KafkaException"/>. Prefer this over <c>new KafkaException(errorCode, ...)</c>
    /// at error-surfacing call sites so callers can catch the typed exception.
    /// </summary>
    public static KafkaException FromErrorCode(ErrorCode errorCode, string message)
    {
        return errorCode switch
        {
            Protocol.ErrorCode.TopicAuthorizationFailed
                or Protocol.ErrorCode.GroupAuthorizationFailed
                or Protocol.ErrorCode.ClusterAuthorizationFailed
                or Protocol.ErrorCode.TransactionalIdAuthorizationFailed
                or Protocol.ErrorCode.DelegationTokenAuthorizationFailed
                => new AuthorizationException(errorCode, message),
            Protocol.ErrorCode.SaslAuthenticationFailed
                => new AuthenticationException(errorCode, message),
            _ => new KafkaException(errorCode, message),
        };
    }
}

/// <summary>
/// Exception thrown when a consumer detects that a partition log was truncated and
/// <c>auto.offset.reset</c> is configured as <c>none</c>.
/// </summary>
public sealed class LogTruncationException : KafkaException
{
    /// <summary>
    /// Creates a log truncation exception for the corrected partition offsets.
    /// </summary>
    public LogTruncationException(IReadOnlyList<TopicPartitionOffset> truncationOffsets)
        : base(Protocol.ErrorCode.OffsetOutOfRange, CreateMessage(truncationOffsets))
    {
        TruncationOffsets = new ReadOnlyCollection<TopicPartitionOffset>(truncationOffsets.ToArray());
    }

    /// <summary>
    /// The first divergent offset and last common leader epoch for each truncated partition.
    /// </summary>
    public IReadOnlyList<TopicPartitionOffset> TruncationOffsets
    {
        get;
    }

    private static string CreateMessage(IReadOnlyList<TopicPartitionOffset> truncationOffsets)
    {
        ArgumentNullException.ThrowIfNull(truncationOffsets);
        if (truncationOffsets.Count == 0)
        {
            throw new ArgumentException("At least one truncation offset is required.", nameof(truncationOffsets));
        }

        return truncationOffsets.Count == 1
            ? $"Log truncation detected for {truncationOffsets[0].Topic}-{truncationOffsets[0].Partition} " +
              $"at offset {truncationOffsets[0].Offset}"
            : $"Log truncation detected for {truncationOffsets.Count} partitions";
    }
}

/// <summary>
/// Identifies the kind of timeout that occurred.
/// </summary>
public enum TimeoutKind
{
    /// <summary>
    /// The timeout kind was not specified. Used by basic constructors that don't provide timeout context.
    /// </summary>
    Unspecified = 0,

    /// <summary>
    /// A metadata fetch operation timed out (e.g., initial metadata, topic metadata refresh).
    /// </summary>
    Metadata,

    /// <summary>
    /// Message delivery timed out after exhausting retries within the delivery timeout window.
    /// </summary>
    Delivery,

    /// <summary>
    /// A connection attempt to a broker timed out.
    /// Reserved for future use by the networking layer.
    /// </summary>
    Connection,

    /// <summary>
    /// Reserved for future use: poll operations that exceed configured timeout.
    /// </summary>
    Poll,

    /// <summary>
    /// A flush operation timed out waiting for in-flight messages to be delivered.
    /// </summary>
    Flush,

    /// <summary>
    /// A transaction operation timed out.
    /// Reserved for future use by the transaction coordinator.
    /// </summary>
    Transaction,

    /// <summary>
    /// A produce call timed out waiting for buffer memory to become available (max.block.ms exceeded).
    /// This occurs when the producer is generating messages faster than they can be sent,
    /// causing <see cref="Producer.ProducerOptions.BufferMemory"/> to be exhausted.
    /// </summary>
    MaxBlock,

    /// <summary>
    /// A consumer group rebalance operation timed out waiting to join or sync with the group.
    /// </summary>
    Rebalance,

    /// <summary>
    /// A finite client API operation exceeded its aggregate configured timeout.
    /// </summary>
    Api,
}

/// <summary>
/// Exception thrown when no bootstrap server name can be resolved before the configured
/// KIP-909 bootstrap resolution deadline. This error is non-retriable.
/// </summary>
public sealed class BootstrapResolutionException : KafkaException
{
    /// <summary>
    /// Creates a bootstrap resolution exception.
    /// </summary>
    public BootstrapResolutionException(
        IReadOnlyList<string> unresolvedBootstrapServers,
        TimeSpan timeout)
        : base(CreateMessage(unresolvedBootstrapServers, timeout))
    {
        UnresolvedBootstrapServers = CopyServers(unresolvedBootstrapServers);
        Timeout = timeout;
    }

    /// <summary>
    /// Creates a bootstrap resolution exception with the last DNS failure.
    /// </summary>
    public BootstrapResolutionException(
        IReadOnlyList<string> unresolvedBootstrapServers,
        TimeSpan timeout,
        Exception innerException)
        : base(CreateMessage(unresolvedBootstrapServers, timeout), innerException)
    {
        UnresolvedBootstrapServers = CopyServers(unresolvedBootstrapServers);
        Timeout = timeout;
    }

    /// <summary>
    /// Bootstrap server endpoints that remained unresolved.
    /// </summary>
    public IReadOnlyList<string> UnresolvedBootstrapServers
    {
        get;
    }

    /// <summary>
    /// Configured bootstrap DNS resolution timeout.
    /// </summary>
    public TimeSpan Timeout
    {
        get;
    }

    private static ReadOnlyCollection<string> CopyServers(IReadOnlyList<string> unresolvedBootstrapServers)
    {
        return new(unresolvedBootstrapServers.ToArray());
    }

    private static string CreateMessage(IReadOnlyList<string> unresolvedBootstrapServers, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(unresolvedBootstrapServers);
        if (unresolvedBootstrapServers.Count == 0)
        {
            throw new ArgumentException("At least one unresolved bootstrap server is required.", nameof(unresolvedBootstrapServers));
        }

        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Bootstrap resolution timeout cannot be negative.");
        }

        return $"Could not resolve bootstrap server DNS within {timeout.TotalMilliseconds}ms: " +
               string.Join(", ", unresolvedBootstrapServers);
    }
}

/// <summary>
/// Exception thrown when a Kafka operation times out.
/// Provides structured context about the kind of timeout, how long elapsed,
/// and what the configured timeout was.
/// </summary>
public sealed class KafkaTimeoutException : KafkaException
{
    /// <summary>
    /// Creates a new KafkaTimeoutException.
    /// </summary>
    public KafkaTimeoutException() : base()
    {
    }

    /// <summary>
    /// Creates a new KafkaTimeoutException with a message.
    /// </summary>
    public KafkaTimeoutException(string message) : base(message)
    {
    }

    /// <summary>
    /// Creates a new KafkaTimeoutException with a message and inner exception.
    /// </summary>
    public KafkaTimeoutException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>
    /// Creates a new KafkaTimeoutException with timeout context.
    /// </summary>
    /// <param name="timeoutKind">The kind of timeout that occurred.</param>
    /// <param name="elapsed">The time that elapsed before the timeout.</param>
    /// <param name="configured">The configured timeout duration.</param>
    /// <param name="message">A descriptive error message.</param>
    public KafkaTimeoutException(TimeoutKind timeoutKind, TimeSpan elapsed, TimeSpan configured, string message)
        : base(message)
    {
        TimeoutKind = timeoutKind;
        Elapsed = elapsed;
        Configured = configured;
    }

    /// <summary>
    /// Creates a new KafkaTimeoutException with timeout context and an inner exception.
    /// </summary>
    /// <param name="timeoutKind">The kind of timeout that occurred.</param>
    /// <param name="elapsed">The time that elapsed before the timeout.</param>
    /// <param name="configured">The configured timeout duration.</param>
    /// <param name="message">A descriptive error message.</param>
    /// <param name="innerException">The inner exception.</param>
    public KafkaTimeoutException(TimeoutKind timeoutKind, TimeSpan elapsed, TimeSpan configured, string message,
        Exception innerException) : base(message, innerException)
    {
        TimeoutKind = timeoutKind;
        Elapsed = elapsed;
        Configured = configured;
    }

    internal KafkaTimeoutException(TimeoutKind timeoutKind, TimeSpan elapsed, TimeSpan configured, ErrorCode errorCode,
        string message, bool isRetriable) : base(errorCode, message, isRetriable)
    {
        TimeoutKind = timeoutKind;
        Elapsed = elapsed;
        Configured = configured;
    }

    /// <summary>
    /// The kind of timeout that occurred.
    /// </summary>
    public TimeoutKind TimeoutKind
    {
        get; init;
    }

    /// <summary>
    /// The amount of time that elapsed before the timeout.
    /// </summary>
    public TimeSpan Elapsed
    {
        get; init;
    }

    /// <summary>
    /// The configured timeout duration that was exceeded.
    /// </summary>
    public TimeSpan Configured
    {
        get; init;
    }
}

/// <summary>
/// Exception thrown when a produce operation fails.
/// </summary>
public sealed class ProduceException : KafkaException
{
    public ProduceException() : base()
    {
    }

    public ProduceException(string message) : base(message)
    {
    }

    public ProduceException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
    }

    internal ProduceException(ErrorCode errorCode, string message, bool isRetriable) : base(errorCode, message, isRetriable)
    {
    }

    public ProduceException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public ProduceException(ProduceErrorKind kind, string message) : base(message)
    {
        Kind = kind;
    }

    public ProduceException(ProduceErrorKind kind, string message, Exception innerException)
        : base(message, innerException)
    {
        Kind = kind;
    }

    /// <summary>
    /// The local producer failure kind, when the failure was not represented by a Kafka protocol error code.
    /// </summary>
    public ProduceErrorKind Kind
    {
        get; init;
    }

    /// <summary>
    /// The topic the produce was for.
    /// </summary>
    public string? Topic
    {
        get; init;
    }

    /// <summary>
    /// The partition the produce was for.
    /// </summary>
    public int? Partition
    {
        get; init;
    }
}

/// <summary>
/// Identifies local producer failure kinds that do not have Kafka protocol error codes.
/// </summary>
public enum ProduceErrorKind
{
    /// <summary>
    /// No local failure kind was specified.
    /// </summary>
    None = 0,

    /// <summary>
    /// The produce was failed because the application purged it.
    /// </summary>
    Purged,

    /// <summary>
    /// The produce belonged to a transaction that was aborted before its batch was sent, so its
    /// records were never written. Java's <c>TransactionAbortedException</c>. A produce that was
    /// still waiting to be appended (for topic metadata or a serializer) when its transaction
    /// was committed fails the same way: the commit does not include it.
    /// </summary>
    TransactionAborted,

    /// <summary>
    /// The producer could not allocate a batch arena because the GC heap is at its limit, and no
    /// batch of this producer was in flight whose completion could free one.
    /// </summary>
    ArenaAllocationFailed
}

/// <summary>
/// Exception thrown when a consume operation fails.
/// </summary>
public sealed class ConsumeException : KafkaException
{
    public ConsumeException() : base()
    {
    }

    public ConsumeException(string message) : base(message)
    {
    }

    public ConsumeException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
    }

    internal ConsumeException(ErrorCode errorCode, string message, bool isRetriable) : base(errorCode, message, isRetriable)
    {
    }

    internal ConsumeException(ErrorCode errorCode, string message, bool isRetriable, Exception innerException)
        : base(errorCode, message, isRetriable, innerException)
    {
    }

    public ConsumeException(string message, Exception innerException) : base(message, innerException)
    {
    }

    private ConsumeException(string message, Exception innerException, TopicPartitionOffset skipOffset)
        : base(message, innerException)
    {
        SkipOffset = skipOffset;
    }

    /// <summary>
    /// Where a seek skips the record batch this error is about: the offset after the batch's last record.
    /// Set for a batch that decompresses to more than the consumer's <c>MaxDecompressedBatchBytes</c>,
    /// null for every other error. Records after the batch's first offset but inside it cannot be read
    /// on their own, because the broker returns the whole batch for any offset in it.
    /// </summary>
    public TopicPartitionOffset? SkipOffset
    {
        get;
    }

    /// <summary>
    /// Wraps a failure to read the record batches of a partition. A missing codec gets a message that
    /// names the fix, since "failed to parse" reads like corrupt data on the broker.
    /// </summary>
    internal static ConsumeException ForRecordBatchReadFailure(
        string topic,
        int partition,
        Exception error,
        bool canSeek = true)
    {
        const string ShareGroupSkip = " The records after it are delivered; the batch goes back to the broker, "
            + "which delivers it again and archives it at the share group's delivery count limit.";
        if (error is CompressionCodecNotRegisteredException missingCodec)
        {
            string missingCodecMessage =
                $"Records in {topic}-{partition} are compressed with {missingCodec.Type}, but no {missingCodec.Type} codec is registered. "
                + CompressionCodecNotRegisteredException.GetRegistrationHint(missingCodec.Type);
            return new ConsumeException(canSeek ? missingCodecMessage : missingCodecMessage + ShareGroupSkip, error);
        }

        if (error is DecompressedBatchTooLargeException tooLarge)
        {
            string message =
                $"The record batch at offsets {tooLarge.BaseOffset} to {tooLarge.NextOffset - 1} in {topic}-{partition} "
                + $"needs more than {tooLarge.MaxDecompressedBatchBytes} bytes to decompress, the consumer's "
                + "MaxDecompressedBatchBytes. Raise the limit if its producer writes batches that large";
            if (!canSeek)
            {
                return new ConsumeException(message + "." + ShareGroupSkip, error);
            }

            return new ConsumeException(
                message + $", or seek to offset {tooLarge.NextOffset} (SkipOffset) to skip the batch.",
                error,
                new TopicPartitionOffset(topic, partition, tooLarge.NextOffset));
        }

        return new ConsumeException($"Failed to parse record batch for {topic}-{partition}", error);
    }
}

/// <summary>
/// Exception thrown when a group operation fails.
/// </summary>
public sealed class GroupException : KafkaException
{
    public GroupException() : base()
    {
    }

    public GroupException(string message) : base(message)
    {
    }

    public GroupException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public GroupException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
    }

    internal GroupException(ErrorCode errorCode, string message, Exception innerException)
        : base(errorCode, message, innerException)
    {
    }

    internal GroupException(ErrorCode errorCode, string message, bool isRetriable)
        : base(errorCode, message, isRetriable)
    {
    }

    /// <summary>
    /// The group ID.
    /// </summary>
    public string? GroupId
    {
        get; init;
    }
}

/// <summary>
/// Exception thrown when a transaction operation fails.
/// </summary>
/// <remarks>
/// KIP-1050 categorizes transaction errors so callers can react consistently.
/// The category is expressed through the concrete type:
/// <see cref="AbortableTransactionException"/> (abort the current transaction, then reuse
/// the producer) and <see cref="FatalTransactionException"/> (close the producer and create
/// a new instance). A plain <see cref="TransactionException"/> carries no specific recovery
/// requirement.
/// </remarks>
public class TransactionException : KafkaException
{
    public TransactionException() : base()
    {
    }

    public TransactionException(string message) : base(message)
    {
    }

    public TransactionException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public TransactionException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
    }

    internal TransactionException(ErrorCode errorCode, string message, Exception innerException)
        : base(errorCode, message, innerException)
    {
    }

    /// <summary>
    /// The transactional ID.
    /// </summary>
    public string? TransactionalId
    {
        get; init;
    }
}

/// <summary>
/// Exception thrown when a transactional operation fails with an abortable error.
/// The current transaction is broken and must be rolled back by calling
/// <c>AbortAsync()</c>; the producer remains usable for a new transaction afterward.
/// </summary>
public sealed class AbortableTransactionException : TransactionException
{
    public AbortableTransactionException() : base()
    {
    }

    public AbortableTransactionException(string message) : base(message)
    {
    }

    public AbortableTransactionException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public AbortableTransactionException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
    }

    internal AbortableTransactionException(ErrorCode errorCode, string message, Exception innerException)
        : base(errorCode, message, innerException)
    {
    }
}

/// <summary>
/// Exception thrown when a transactional operation fails with a fatal error, such as the
/// producer being fenced. The producer is irrecoverably broken and must be closed; create a
/// new producer instance to continue producing transactionally. <see cref="KafkaException.IsFatal"/>
/// is always <see langword="true"/>.
/// </summary>
public sealed class FatalTransactionException : TransactionException
{
    public FatalTransactionException() : base()
    {
        MarkFatal();
    }

    public FatalTransactionException(string message) : base(message)
    {
        MarkFatal();
    }

    public FatalTransactionException(string message, Exception innerException) : base(message, innerException)
    {
        MarkFatal();
    }

    public FatalTransactionException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
        MarkFatal();
    }

    internal FatalTransactionException(ErrorCode errorCode, string message, Exception innerException)
        : base(errorCode, message, innerException)
    {
        MarkFatal();
    }
}

/// <summary>
/// Exception thrown when the connected Kafka broker does not meet the minimum version requirements.
/// This is a non-retriable, permanent error — retrying against the same cluster will not help.
/// </summary>
public sealed class BrokerVersionException : KafkaException
{
    public BrokerVersionException() : base()
    {
    }

    public BrokerVersionException(string message) : base(message)
    {
    }

    public BrokerVersionException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public BrokerVersionException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
    }
}

/// <summary>
/// Exception thrown when authentication fails.
/// </summary>
public sealed class AuthenticationException : KafkaException
{
    internal bool IsTlsHandshakeFailure
    {
        get;
    }

    public AuthenticationException() : base()
    {
    }

    public AuthenticationException(string message) : base(message)
    {
    }

    public AuthenticationException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public AuthenticationException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
    }

    private AuthenticationException(string message, Exception innerException, bool isTlsHandshakeFailure)
        : base(message, innerException)
    {
        IsTlsHandshakeFailure = isTlsHandshakeFailure;
    }

    private AuthenticationException(string message, bool isRetriable) : base(message, isRetriable)
    {
    }

    private AuthenticationException(string message, bool isRetriable, Exception innerException)
        : base(message, isRetriable, innerException)
    {
    }

    /// <summary>
    /// The token endpoint could not issue a token right now. No broker rejected a credential, so
    /// the failure is retriable, like a token endpoint that refuses the connection.
    /// </summary>
    internal static AuthenticationException FromTemporaryTokenEndpointFailure(string message)
    {
        return new(message, isRetriable: true);
    }

    /// <summary>
    /// An AWS credentials service could not supply credentials right now. It is retriable for the
    /// same reason as <see cref="FromTemporaryTokenEndpointFailure"/>.
    /// </summary>
    internal static AuthenticationException FromTemporaryAwsCredentialsFailure(string message, Exception innerException)
    {
        return new(message, isRetriable: true, innerException);
    }

    internal static AuthenticationException FromTlsHandshake(string message, Exception innerException)
    {
        return new(message, innerException, isTlsHandshakeFailure: true);
    }
}

/// <summary>
/// Exception thrown when authorization fails.
/// </summary>
public sealed class AuthorizationException : KafkaException
{
    public AuthorizationException() : base()
    {
    }

    public AuthorizationException(string message) : base(message)
    {
    }

    public AuthorizationException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public AuthorizationException(ErrorCode errorCode, string message) : base(errorCode, message)
    {
    }

    /// <summary>
    /// A denial the client keeps retrying by itself, such as a group heartbeat that names a topic
    /// the principal may not describe: <see cref="KafkaException.IsRetriable"/> is
    /// <paramref name="isRetriable"/> instead of the error code's default.
    /// </summary>
    internal AuthorizationException(ErrorCode errorCode, string message, bool isRetriable)
        : base(errorCode, message, isRetriable)
    {
    }

    /// <summary>
    /// The operation that was denied.
    /// </summary>
    public string? Operation
    {
        get; init;
    }

    /// <summary>
    /// The resource that was denied.
    /// </summary>
    public string? Resource
    {
        get; init;
    }
}

/// <summary>
/// Exception thrown when serialization or deserialization fails.
/// </summary>
public class SerializationException : KafkaException
{
    public SerializationException() : base()
    {
    }

    public SerializationException(string message) : base(message)
    {
    }

    public SerializationException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>
    /// Creates a serialization exception with context about what was being serialized.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying exception.</param>
    /// <param name="topic">The topic being produced to or consumed from.</param>
    /// <param name="component">The component (key or value) that failed to serialize.</param>
    public SerializationException(string message, Exception innerException, string? topic, SerializationComponent component)
        : base(message, innerException)
    {
        Topic = topic;
        Component = component;
    }

    /// <summary>
    /// The topic involved in the serialization operation.
    /// </summary>
    public string? Topic
    {
        get; init;
    }

    /// <summary>
    /// The component (key or value) that failed to serialize.
    /// </summary>
    public SerializationComponent Component
    {
        get; init;
    }
}

/// <summary>
/// Identifies which record component failed deserialization.
/// </summary>
public enum DeserializationExceptionOrigin
{
    /// <summary>The record key failed deserialization.</summary>
    Key,

    /// <summary>The record value failed deserialization.</summary>
    Value
}

/// <summary>
/// Exception thrown when a consumed record key or value cannot be deserialized.
/// Carries an owned snapshot of the failed record so callers can inspect, retry, skip,
/// or publish it after the consumer releases its pooled fetch buffer.
/// </summary>
/// <remarks>
/// <see cref="KeyData"/>, <see cref="ValueData"/>, and header values are copied only on
/// deserialization failure. A <see langword="null"/> key or value remains <see langword="null"/>;
/// an empty non-null key or value is represented by an empty array. The returned arrays are
/// owned by this exception and remain valid for its lifetime.
/// </remarks>
public sealed class RecordDeserializationException : SerializationException
{
    /// <summary>
    /// Creates a record deserialization exception and takes owned snapshots of the supplied data.
    /// </summary>
    public RecordDeserializationException(
        DeserializationExceptionOrigin origin,
        TopicPartition topicPartition,
        long offset,
        long timestampMs,
        Consumer.TimestampType timestampType,
        ReadOnlyMemory<byte>? keyData,
        ReadOnlyMemory<byte>? valueData,
        IReadOnlyList<Header>? headers,
        Exception innerException)
        : base(
            CreateMessage(origin, topicPartition, offset),
            innerException,
            topicPartition.Topic,
            ToSerializationComponent(origin))
    {
        Origin = origin;
        TopicPartition = topicPartition;
        Offset = offset;
        TimestampMs = timestampMs;
        TimestampType = timestampType;
        KeyData = CopyData(keyData);
        ValueData = CopyData(valueData);
        Headers = CopyHeaders(headers);
    }

    internal RecordDeserializationException(
        DeserializationExceptionOrigin origin,
        TopicPartition topicPartition,
        long offset,
        long timestampMs,
        Consumer.TimestampType timestampType,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        Header[]? headers,
        int headerCount,
        Exception innerException)
        : base(
            CreateMessage(origin, topicPartition, offset),
            innerException,
            topicPartition.Topic,
            ToSerializationComponent(origin))
    {
        Origin = origin;
        TopicPartition = topicPartition;
        Offset = offset;
        TimestampMs = timestampMs;
        TimestampType = timestampType;
        KeyData = isKeyNull ? null : keyData.ToArray();
        ValueData = isValueNull ? null : valueData.ToArray();
        Headers = CopyHeaders(headers, headerCount);
    }

    /// <summary>The record component whose deserializer failed.</summary>
    public DeserializationExceptionOrigin Origin
    {
        get;
    }

    /// <summary>The topic and partition containing the failed record.</summary>
    public TopicPartition TopicPartition
    {
        get;
    }

    /// <summary>The failed record offset.</summary>
    public long Offset
    {
        get;
    }

    /// <summary>The failed record timestamp as raw Unix milliseconds.</summary>
    public long TimestampMs
    {
        get;
    }

    /// <summary>The failed record timestamp.</summary>
    public DateTimeOffset Timestamp => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs);

    /// <summary>The failed record timestamp type.</summary>
    public Consumer.TimestampType TimestampType
    {
        get;
    }

    /// <summary>
    /// Owned raw key bytes, or <see langword="null"/> when the Kafka record key was null.
    /// </summary>
    public byte[]? KeyData
    {
        get;
    }

    /// <summary>
    /// Owned raw value bytes, or <see langword="null"/> when the Kafka record value was null.
    /// </summary>
    public byte[]? ValueData
    {
        get;
    }

    /// <summary>
    /// Owned record headers in wire order. Duplicate keys and null values are preserved.
    /// </summary>
    public IReadOnlyList<Header> Headers
    {
        get;
    }

    /// <summary>
    /// Identifies the record's acquisition when a share consumer threw this exception, otherwise
    /// <see langword="null"/>. <c>PollAsync</c> sets a <c>ShareConsumeResult</c> whose key and value are the types'
    /// defaults, and <c>PollBatchesAsync</c> sets the <c>ShareBatchStorage</c> that tracks the record's outcome.
    /// </summary>
    internal object? ShareRecord
    {
        get; set;
    }

    /// <summary>
    /// The generation of the fetch the record came from, as in <c>ConsumeResult.FetchGeneration</c>,
    /// or 0 when the consumer did not set it. Identifies the ownership the record was read under.
    /// </summary>
    internal int FetchGeneration
    {
        get; set;
    }

    /// <summary>The record's leader epoch, or <see langword="null"/> when unknown.</summary>
    internal int? LeaderEpoch
    {
        get; set;
    }

    private static string CreateMessage(
        DeserializationExceptionOrigin origin,
        TopicPartition topicPartition,
        long offset)
    {
        return $"Failed to deserialize record {GetOriginName(origin)} for " +
           $"{topicPartition.Topic}-{topicPartition.Partition} at offset {offset}";
    }

    private static string GetOriginName(DeserializationExceptionOrigin origin)
    {
        return origin switch
        {
            DeserializationExceptionOrigin.Key => "key",
            DeserializationExceptionOrigin.Value => "value",
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null)
        };
    }

    private static SerializationComponent ToSerializationComponent(
        DeserializationExceptionOrigin origin)
    {
        return origin switch
        {
            DeserializationExceptionOrigin.Key => SerializationComponent.Key,
            DeserializationExceptionOrigin.Value => SerializationComponent.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null)
        };
    }

    private static byte[]? CopyData(ReadOnlyMemory<byte>? data)
    {
        return data?.ToArray();
    }

    private static IReadOnlyList<Header> CopyHeaders(IReadOnlyList<Header>? headers)
    {
        if (headers is null || headers.Count == 0)
        {
            return Array.Empty<Header>();
        }

        var copy = new Header[headers.Count];
        for (int i = 0; i < headers.Count; i++)
        {
            copy[i] = CopyHeader(headers[i]);
        }

        return new ReadOnlyCollection<Header>(copy);
    }

    private static IReadOnlyList<Header> CopyHeaders(Header[]? headers, int headerCount)
    {
        if (headers is null || headerCount == 0)
        {
            return Array.Empty<Header>();
        }

        var copy = new Header[headerCount];
        for (int i = 0; i < headerCount; i++)
        {
            copy[i] = CopyHeader(headers[i]);
        }

        return new ReadOnlyCollection<Header>(copy);
    }

    private static Header CopyHeader(Header header)
    {
        return new(
            header.Key,
            header.IsValueNull ? ReadOnlyMemory<byte>.Empty : header.Value.ToArray(),
            header.IsValueNull);
    }
}
