#if !NET9_0_OR_GREATER
using StringSet = System.Collections.Generic.IReadOnlyCollection<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using StringSet = System.Collections.Generic.IReadOnlySet<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.ShareConsumer;

/// <summary>
/// Interface for Kafka share consumer (KIP-932).
/// Share consumers provide queue-semantics consumption with record-level acknowledgement.
/// Records are acquired with locks and must be acknowledged (accepted, released, or rejected).
/// <para>
/// <b>Thread safety:</b> This interface is not thread-safe. All methods — <see cref="Subscribe"/>,
/// <see cref="Unsubscribe"/>, <see cref="PollAsync"/>, <see cref="Acknowledge"/>, and
/// <see cref="CommitAsync"/> — must be called from the same thread or with external synchronization.
/// </para>
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public interface IKafkaShareConsumer<TKey, TValue> : IInitializableKafkaClient, IAsyncDisposable
{
    /// <summary>
    /// Gets the current topic subscription.
    /// </summary>
    StringSet Subscription
    {
        get;
    }

    /// <summary>
    /// Gets the current partition assignment from the share group coordinator.
    /// </summary>
    TopicPartitionSet Assignment
    {
        get;
    }

    /// <summary>
    /// Gets the member ID (client-generated UUID) if part of a share group.
    /// </summary>
    string? MemberId
    {
        get;
    }

    /// <summary>
    /// Gets the acquisition lock timeout reported by the latest applicable ShareFetch or
    /// renewal ShareAcknowledge response, or <see langword="null"/> before one is available.
    /// </summary>
    int? AcquisitionLockTimeoutMs
    {
        get;
    }

    /// <summary>
    /// Subscribes to topics. Share groups do not support manual partition assignment.
    /// </summary>
    IKafkaShareConsumer<TKey, TValue> Subscribe(params string[] topics);

    /// <summary>
    /// Unsubscribes from all topics and leaves the share group.
    /// Any pending unacknowledged records are released back to the group (best-effort)
    /// so other members can claim them without waiting for the acquisition lock to expire.
    /// Acknowledgements the application already recorded are sent unchanged, as on <c>CloseAsync</c>.
    /// <para>
    /// The release and the leave run in the background; the next poll, <c>CloseAsync</c> and
    /// <c>DisposeAsync</c> wait for them. A later <see cref="Subscribe"/> and poll rejoin the group.
    /// </para>
    /// </summary>
    IKafkaShareConsumer<TKey, TValue> Unsubscribe();

    /// <summary>
    /// Polls for records from the share group. Returns an async enumerable of acquired records.
    /// <para>
    /// Each round yields at most <see cref="ShareConsumerOptions.MaxPollRecords"/> records.
    /// Acquired records beyond that limit, or left undisclosed when enumeration stops,
    /// remain available to later polls. Only delivered records participate in implicit acceptance.
    /// </para>
    /// <para>
    /// Cancelling stops the wait immediately. A ShareFetch already sent to the broker keeps
    /// running, and the next poll delivers the records it acquired, as the Java consumer does.
    /// <see cref="CommitAsync"/> waits for that request before it sends acknowledgements.
    /// </para>
    /// <para>
    /// <b>Important:</b> In <see cref="ShareAcknowledgementMode.Implicit"/> mode, records from
    /// the previous poll that were not explicitly acknowledged via <see cref="Acknowledge"/> are
    /// accepted automatically. In <see cref="ShareAcknowledgementMode.Explicit"/> mode, only
    /// records passed to <see cref="Acknowledge"/> are sent to the broker.
    /// </para>
    /// <para>
    /// Borrowed key/value memory and header value views remain valid until the next poll
    /// round starts or this consumer is disposed, including after iterator disposal.
    /// Acknowledge Renew before that boundary to retain borrowed storage for replay.
    /// Copy borrowed data that must outlive delivery without renewal.
    /// </para>
    /// </summary>
    /// <exception cref="Dekaf.Errors.RecordDeserializationException">
    /// The key or value of a record cannot be deserialized. The records before it were returned first. The record is
    /// released for redelivery, unless
    /// <see cref="ShareConsumerDeserializationExtensions.Acknowledge{TKey, TValue}(IKafkaShareConsumer{TKey, TValue}, Dekaf.Errors.RecordDeserializationException, AcknowledgeType)"/>
    /// sets another outcome before the next poll or commit. Poll again to continue with the records after it.
    /// </exception>
    IAsyncEnumerable<ShareConsumeResult<TKey, TValue>> PollAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the acknowledgement type for a specific record. Renewal is supported only in
    /// explicit acknowledgement mode and requires ShareFetch/ShareAcknowledge v2.
    /// In implicit mode, delivered records are accepted only when the next poll or commit submits them.
    /// <para>
    /// <b>Warning:</b> In implicit mode, call this before the next <see cref="PollAsync"/> or
    /// <see cref="CommitAsync"/> if you need to release or reject a record.
    /// </para>
    /// </summary>
    /// <param name="record">The record to acknowledge.</param>
    /// <param name="type">The acknowledgement type. Defaults to Accept.</param>
    void Acknowledge(ShareConsumeResult<TKey, TValue> record, AcknowledgeType type = AcknowledgeType.Accept);

    /// <summary>
    /// Commits all pending acknowledgements to the broker via a standalone ShareAcknowledge request.
    /// In implicit mode, pending records default to accepted.
    /// </summary>
    ValueTask CommitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes share sessions and leaves the group. Delivered records still awaiting implicit
    /// acceptance are released, including when DisposeAsync runs after a processing exception.
    /// Explicit Accept/Release/Reject dispositions and outcomes already submitted by poll/commit
    /// are preserved. Pending Renew is attempted without accepting the record; closing the session
    /// then releases remaining acquisition locks and stops renewal replay.
    /// Shutdown is best-effort. If cancellation or a broker failure prevents release, remaining
    /// locks expire on the broker. Call CommitAsync after successful processing if implicit records
    /// must be accepted before closing; DisposeAsync additionally releases local resources.
    /// </summary>
    ValueTask CloseAsync(CancellationToken cancellationToken = default);
}
