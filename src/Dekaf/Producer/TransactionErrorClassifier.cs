namespace Dekaf.Producer;

/// <summary>Ordered by severity: a response with several errors acts on the highest.</summary>
internal enum TransactionErrorClassification
{
    Retriable,
    Abortable,
    Fatal
}

internal static class TransactionErrorClassifier
{
    internal static TransactionErrorClassification Classify(Protocol.ErrorCode errorCode, bool tv2)
    {
        return errorCode switch
        {
            // Fatal (application-recoverable per KIP-1050): the producer is fenced or
            // irrecoverably broken and must be closed; a new instance is required.
            Protocol.ErrorCode.ProducerFenced => TransactionErrorClassification.Fatal,
            Protocol.ErrorCode.TransactionalIdAuthorizationFailed => TransactionErrorClassification.Fatal,
            Protocol.ErrorCode.TransactionCoordinatorFenced => TransactionErrorClassification.Fatal,
            Protocol.ErrorCode.InvalidProducerEpoch => TransactionErrorClassification.Fatal,

            // In Transactions V2 (KIP-890) an unexpected producer-id mapping is fatal;
            // in V1 the transaction can still be aborted.
            Protocol.ErrorCode.InvalidProducerIdMapping => tv2
                ? TransactionErrorClassification.Fatal
                : TransactionErrorClassification.Abortable,

            // Retriable: transient coordinator/transaction state; retry with backoff.
            Protocol.ErrorCode.CoordinatorLoadInProgress => TransactionErrorClassification.Retriable,
            Protocol.ErrorCode.CoordinatorNotAvailable => TransactionErrorClassification.Retriable,
            Protocol.ErrorCode.NotCoordinator => TransactionErrorClassification.Retriable,
            Protocol.ErrorCode.ConcurrentTransactions => TransactionErrorClassification.Retriable,
            Protocol.ErrorCode.UnknownTopicId => TransactionErrorClassification.Retriable,
            Protocol.ErrorCode.UnknownTopicOrPartition => TransactionErrorClassification.Retriable,

            // Abortable: the current transaction is broken and must be aborted, but the
            // producer stays usable for a new transaction. TransactionAbortable is the
            // dedicated KIP-890 signal; the default below also lands here per KIP-1050.
            Protocol.ErrorCode.TransactionAbortable => TransactionErrorClassification.Abortable,
            Protocol.ErrorCode.InvalidTxnState => TransactionErrorClassification.Abortable,

            _ => TransactionErrorClassification.Abortable
        };
    }

    /// <summary>
    /// Classifies a <c>TxnOffsetCommit</c> partition error (Java 4.4 <c>TxnOffsetCommitHandler</c>).
    /// A consumer group mismatch (<see cref="IsConsumerGroupMismatch"/>) and a fenced static member
    /// only break this transaction: the application aborts it and continues once the consumer has
    /// rejoined. A coordinator timeout is retried, and the next attempt looks the group coordinator
    /// up again. A broker that cannot store transactional offsets fails every transaction, so
    /// <c>UnsupportedForMessageFormat</c> is fatal. Errors Java reports as unexpected and therefore
    /// fatal (<c>InvalidTxnState</c>, <c>UnknownServerError</c>, <c>OffsetMetadataTooLarge</c>, ...)
    /// deliberately stay abortable per KIP-1050: the transaction is lost either way, and aborting it
    /// keeps the producer usable. Everything else follows <see cref="Classify"/>.
    /// </summary>
    internal static TransactionErrorClassification ClassifyTxnOffsetCommit(Protocol.ErrorCode errorCode, bool tv2)
    {
        return errorCode switch
        {
            _ when IsConsumerGroupMismatch(errorCode) => TransactionErrorClassification.Abortable,
            Protocol.ErrorCode.FencedInstanceId => TransactionErrorClassification.Abortable,
            Protocol.ErrorCode.RequestTimedOut => TransactionErrorClassification.Retriable,
            Protocol.ErrorCode.UnsupportedForMessageFormat => TransactionErrorClassification.Fatal,
            _ => Classify(errorCode, tv2)
        };
    }

    /// <summary>
    /// A <c>TxnOffsetCommit</c> error that means the consumer group metadata the offsets were sent
    /// with is no longer current, typically after a rebalance (Java <c>CommitFailedException</c>).
    /// KIP-1319 keeps the four equivalent: before v6 the coordinator reports a stale member epoch or
    /// a missing group as <c>IllegalGeneration</c>, from v6 as <c>StaleMemberEpoch</c> or
    /// <c>GroupIdNotFound</c>.
    /// </summary>
    internal static bool IsConsumerGroupMismatch(Protocol.ErrorCode errorCode)
    {
        return errorCode is Protocol.ErrorCode.UnknownMemberId
            or Protocol.ErrorCode.IllegalGeneration
            or Protocol.ErrorCode.GroupIdNotFound
            or Protocol.ErrorCode.StaleMemberEpoch;
    }

    /// <summary>
    /// The error code a failed batch reports to the transaction: the delivery timeout as
    /// <c>RequestTimedOut</c>, a Kafka error as its code, anything else (a local failure such as
    /// compression or disposal) as <c>UnknownServerError</c>, which is abortable.
    /// </summary>
    internal static Protocol.ErrorCode GetFailedBatchErrorCode(Exception exception)
    {
        return exception switch
        {
            Errors.KafkaTimeoutException => Protocol.ErrorCode.RequestTimedOut,
            Errors.KafkaException { ErrorCode: { } errorCode } => errorCode,
            _ => Protocol.ErrorCode.UnknownServerError
        };
    }

    /// <summary>
    /// Whether a produce that failed with <paramref name="exception"/> before its record was appended
    /// breaks its transaction, as a Java <c>ApiException</c> from <c>KafkaProducer.doSend</c> does:
    /// a topic, metadata, authorization, record size or buffer memory failure. Not a serialization
    /// or argument error, nor caller cancellation, which Java leaves to the caller too. A
    /// <see cref="Errors.TransactionException"/>, a purge and <c>TransactionAborted</c> report a state
    /// the transaction already has. Only the exception type counts, as in Java, not where it was
    /// thrown: a timeout or authentication failure thrown by a serializer is a loss. Error paths only.
    /// </summary>
    internal static bool IsUnappendedRecordLoss(Exception exception)
    {
        return exception switch
        {
            Errors.SerializationException or Errors.TransactionException => false,
            Errors.ProduceException produce => produce.Kind
                is not (Errors.ProduceErrorKind.Purged or Errors.ProduceErrorKind.TransactionAborted),
            Errors.KafkaTimeoutException
                or Errors.AuthenticationException
                or Errors.AuthorizationException
                or Errors.BrokerVersionException => true,
            // Validation failures of the serializer packages are KafkaExceptions without a code.
            Errors.KafkaException kafka => kafka.ErrorCode is not null,
            _ => false
        };
    }

    /// <summary>
    /// Classifies a produce batch of a transactional producer that failed terminally (Java
    /// <c>TransactionManager.maybeTransitionToErrorState</c>). A fence or an authorization failure
    /// leaves the producer unusable; every other failure means records the caller produced are not
    /// in the transaction, so it can only be aborted. Never <see cref="TransactionErrorClassification.Retriable"/>:
    /// the batch has already failed. <c>InvalidProducerEpoch</c> is abortable here, as in Java
    /// (KIP-588): on a produce it can also mean the coordinator timed the transaction out and bumped
    /// the epoch, and the abort's EndTxn reports a real fence.
    /// </summary>
    internal static TransactionErrorClassification ClassifyFailedBatch(Protocol.ErrorCode errorCode)
    {
        return errorCode is Protocol.ErrorCode.ProducerFenced
            or Protocol.ErrorCode.TransactionalIdAuthorizationFailed
            or Protocol.ErrorCode.ClusterAuthorizationFailed
            or Protocol.ErrorCode.InvalidProducerIdMapping
            ? TransactionErrorClassification.Fatal
            : TransactionErrorClassification.Abortable;
    }

    /// <summary>
    /// A failed-batch error that answers only the producer ID and epoch the batch was stamped with
    /// (a fence of that epoch, or an epoch the broker rejects). For a batch stamped with an identity
    /// the producer has since replaced it says nothing about the current producer. Authorization
    /// and producer-ID-mapping failures are not scoped to the stamp: they are fatal for the
    /// producer whatever epoch the batch carries. Error paths only.
    /// </summary>
    internal static bool IsScopedToProducerEpoch(Protocol.ErrorCode errorCode)
    {
        return errorCode is Protocol.ErrorCode.ProducerFenced or Protocol.ErrorCode.InvalidProducerEpoch;
    }

    /// <summary>
    /// The exception a batch fails with when the broker fenced a producer identity an abort has
    /// since replaced: the transaction its records belonged to has already ended and the producer
    /// ignores the report, so the caller must not be told to close it. Error path only.
    /// </summary>
    internal static Errors.AbortableTransactionException CreateFailureForEarlierProducerEpoch(
        Protocol.ErrorCode errorCode,
        string topic,
        int partition,
        string? transactionalId)
    {
        return new(errorCode,
            $"Produce to {topic}-{partition} failed: {errorCode} for an earlier producer epoch. " +
            "The transaction this record belonged to has already ended; the producer is still usable.")
        {
            TransactionalId = transactionalId
        };
    }
}
