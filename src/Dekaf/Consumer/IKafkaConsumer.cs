#if !DEKAF_ABSTRACTIONS
using Dekaf.Errors;
#endif
using Dekaf.Serialization;
using Dekaf.Telemetry;
#if !NET9_0_OR_GREATER
using StringSet = System.Collections.Generic.IReadOnlyCollection<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using StringSet = System.Collections.Generic.IReadOnlySet<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.Consumer;

#if !DEKAF_ABSTRACTIONS
/// <summary>
/// Interface for Kafka consumer.
/// </summary>
/// <remarks>
/// <para>
/// A consumer supports one read at a time, and only some calls are safe while a read is pending.
/// A read is pending from the call to <see cref="ConsumeOneAsync"/>, or to <c>MoveNextAsync</c> on a
/// consume stream, until that call completes. The body of an <c>await foreach</c> loop runs between
/// reads, so it can make any call except another read, if it awaits the call before the next iteration.
/// </para>
/// <para>
/// <b>Safe while a read is pending, from any thread:</b> the properties,
/// <see cref="CommitAsync(IEnumerable{TopicPartitionOffset}, CancellationToken)"/>, both
/// <c>StoreOffset</c> overloads, <see cref="RegisterMetricForSubscription"/>,
/// <see cref="UnregisterMetricFromSubscription"/>, and every <see cref="Offsets"/> method.
/// <see cref="IConsumerPartitions"/> and <see cref="IConsumerPositions"/> list their own safe calls.
/// </para>
/// <para>
/// <b>Not safe while a read is pending:</b> another read, <c>Subscribe</c>,
/// <see cref="SubscribePattern"/>, <see cref="Unsubscribe"/>,
/// <see cref="CommitAsync(CancellationToken)"/>, <c>CloseAsync</c> and <c>DisposeAsync</c>. They use
/// the fetched records that the read uses, so the read or the call can throw. To make one of these
/// calls from another thread, cancel the read, wait for it to end, make the call, and start a new read.
/// </para>
/// <para>
/// Rebalance callbacks run inside a read, on the task that calls it, as Confluent.Kafka's handlers
/// run inside <c>Consume()</c>: never while the application is between reads, so they need no lock
/// against the code that handles records. <see cref="Unsubscribe"/> is the exception: it delivers
/// its revocation in the background. A callback can also make the calls that
/// <see cref="IRebalanceConsumer"/> offers, on that interface or on this consumer. There,
/// <see cref="CommitAsync(CancellationToken)"/> commits only the offsets that are already stored,
/// except in the revocation that <see cref="Unsubscribe"/> describes.
/// </para>
/// </remarks>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public interface IKafkaConsumer<TKey, TValue> : IInitializableKafkaClient, IAsyncDisposable
{
    /// <summary>
    /// Gets the current subscription.
    /// </summary>
    StringSet Subscription
    {
        get;
    }

    /// <summary>
    /// Gets the current server-side topic regex subscription, if any.
    /// </summary>
    string? SubscriptionPattern
    {
        get;
    }

    /// <summary>
    /// Gets the current assignment.
    /// </summary>
    TopicPartitionSet Assignment
    {
        get;
    }

    /// <summary>
    /// Gets the paused partitions.
    /// </summary>
    TopicPartitionSet Paused
    {
        get;
    }

    /// <summary>
    /// Gets the member ID if part of a consumer group.
    /// </summary>
    string? MemberId
    {
        get;
    }

    /// <summary>
    /// Gets the consumer group metadata for use with transactional producers.
    /// Returns null if not part of a consumer group or if the group has not yet been joined.
    /// </summary>
    ConsumerGroupMetadata? ConsumerGroupMetadata
    {
        get;
    }

    /// <summary>
    /// Gets position and seek operations.
    /// </summary>
    IConsumerPositions Positions
    {
        get;
    }

    /// <summary>
    /// Gets assignment and pause/resume operations.
    /// </summary>
    IConsumerPartitions Partitions
    {
        get;
    }

    /// <summary>
    /// Gets offset lookup operations.
    /// </summary>
    IConsumerOffsets Offsets
    {
        get;
    }

    /// <summary>
    /// Subscribes to topics. The consumer group assigns the partitions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Requires a group ID (<c>WithGroupId</c>). To read partitions without a group, use
    /// <see cref="IConsumerPartitions.Assign"/> on <see cref="Partitions"/>.
    /// </para>
    /// <para>
    /// Replaces the previous subscription. A consumer that is already subscribed keeps the position
    /// of the partitions it has: partitions of topics that stay subscribed continue after the last
    /// record returned, and no record of a removed topic is returned, while the group takes its
    /// partitions back. Offsets stored for them can still be committed until then.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The consumer has no group ID.</exception>
    void Subscribe(params string[] topics);

    /// <summary>
    /// Subscribes to the topics that a client-side filter accepts. The consumer group assigns the partitions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Requires a group ID (<c>WithGroupId</c>). To read partitions without a group, use
    /// <see cref="IConsumerPartitions.Assign"/> on <see cref="Partitions"/>.
    /// </para>
    /// <para>
    /// Replaces the previous subscription and keeps positions as <see cref="Subscribe(string[])"/> does.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The consumer has no group ID.</exception>
    void Subscribe(Func<string, bool> topicFilter);

    /// <summary>
    /// Subscribes to topics matching a broker-side RE2/J regular expression.
    /// </summary>
    /// <remarks>
    /// The pattern is sent to Kafka as-is. .NET regular expression syntax is not translated to RE2/J.
    /// Requires ConsumerGroupHeartbeat v1, available on Kafka 4.1+ brokers.
    /// Replaces the previous subscription and keeps positions as <see cref="Subscribe(string[])"/>
    /// does, but only the broker can evaluate the pattern: records of a topic it does not match can
    /// be returned until the group takes the topic's partitions back.
    /// </remarks>
    /// <param name="pattern">The RE2/J topic regex pattern.</param>
    /// <exception cref="InvalidOperationException">The consumer has no group ID.</exception>
    void SubscribePattern(string pattern);

    /// <summary>
    /// Unsubscribes from all topics.
    /// </summary>
    /// <remarks>
    /// A consumer that has joined its group leaves it: in the background, the rebalance listeners'
    /// <c>OnPartitionsRevokedAsync</c> runs for the partitions the member owns, then the consumer
    /// sends the leave heartbeat and stops heartbeating, so the remaining members take over those
    /// partitions at once. As for any revocation, an auto-commit consumer first commits the offsets
    /// of the records it processed, and <c>CommitAsync()</c> called from that
    /// <c>OnPartitionsRevokedAsync</c> commits what the departing partitions held when
    /// <c>Unsubscribe</c> was called (the consumer clears them immediately). A later subscription
    /// joins the group again.
    /// <see cref="IConsumerPartitions.Assign"/> and <see cref="IConsumerPartitions.IncrementalAssign"/>
    /// end group membership the same way.
    /// </remarks>
    void Unsubscribe();

    /// <summary>
    /// Consumes messages as an async enumerable.
    /// </summary>
    /// <remarks>
    /// This is an intentionally long-lived stream. <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>
    /// does not apply; use <paramref name="cancellationToken"/> to bound its lifetime.
    /// </remarks>
    IAsyncEnumerable<ConsumeResult<TKey, TValue>> ConsumeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Consumes a single message.
    /// </summary>
    /// <returns>The next message, or <see langword="null"/> if the timeout expires before a message is available.</returns>
    /// <exception cref="OperationCanceledException">
    /// The consumer observes cancellation of <paramref name="cancellationToken"/> before delivering a message.
    /// </exception>
    ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Consumes messages in batches for maximum throughput.
    /// Each batch contains all records from a single partition fetch response.
    /// Records within a batch are iterated synchronously (no async overhead per message).
    /// Position tracking is deferred to batch completion.
    /// Configured OnConsume interceptors run in registration order before each record is delivered.
    /// When partition EOF reporting is enabled, EOF is surfaced as a zero-record batch whose
    /// <see cref="ConsumeBatch{TKey,TValue}.IsPartitionEof"/> property is <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// This is an intentionally long-lived stream. <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>
    /// does not apply; use <paramref name="cancellationToken"/> to bound its lifetime.
    /// Requesting the next batch proves only the records enumerated from the current one. A batch
    /// that is not enumerated at all is released: its partition is rewound to its position and the
    /// records are redelivered after a refetch while other partitions continue. Use
    /// <c>Pause</c> to hold a partition's records instead.
    /// </remarks>
    IAsyncEnumerable<ConsumeBatch<TKey, TValue>> ConsumeBatchAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Consumes raw (undeserialized) messages in batches for maximum throughput.
    /// Records provide zero-copy <see cref="ReadOnlyMemory{T}"/> access to key/value data.
    /// No deserialization, header copying, interceptors, or tracing overhead.
    /// When partition EOF reporting is enabled, EOF is surfaced as a zero-record batch whose
    /// <see cref="ConsumeRawBatch.IsPartitionEof"/> property is <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// This is an intentionally long-lived stream. <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>
    /// does not apply; use <paramref name="cancellationToken"/> to bound its lifetime.
    /// As with <see cref="ConsumeBatchAsync"/>, a batch that is not enumerated before the next one is
    /// requested is rewound and redelivered rather than proven.
    /// </remarks>
    IAsyncEnumerable<ConsumeRawBatch> ConsumeRawBatchAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers or replaces an application metric for broker telemetry subscriptions.
    /// </summary>
    /// <param name="metric">The application metric to register.</param>
    void RegisterMetricForSubscription(ApplicationTelemetryMetric metric);

    /// <summary>
    /// Unregisters an application metric from broker telemetry subscriptions.
    /// Missing names are ignored.
    /// </summary>
    /// <param name="name">The application metric name.</param>
    void UnregisterMetricFromSubscription(string name);

    /// <summary>
    /// Commits the offsets of all consumed messages.
    /// Use with OffsetCommitMode.Manual to control when offsets are committed.
    /// </summary>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The consumer was built without a group ID. Configure one with
    /// <see cref="ConsumerBuilder{TKey,TValue}.WithGroupId"/> before committing offsets.
    /// </exception>
    /// <exception cref="GroupException">
    /// The consumer is not an active member of its group, so the coordinator would reject or
    /// mis-attribute the commit. <see cref="KafkaException.IsRetriable"/> is <see langword="false"/>.
    /// <see cref="KafkaException.ErrorCode"/> is <c>FencedMemberEpoch</c> after the group fenced or
    /// forgot the member (its partitions were reported through <c>OnPartitionsLost</c>) or after the
    /// maximum poll interval elapsed, and <c>StaleMemberEpoch</c> when the coordinator rejected the
    /// member epoch while the member was rejoining. Poll to rejoin the group; offsets consumed
    /// under the lost membership are discarded and not committed.
    /// </exception>
    ValueTask CommitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits specific offsets.
    /// </summary>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The consumer was built without a group ID. Configure one with
    /// <see cref="ConsumerBuilder{TKey,TValue}.WithGroupId"/> before committing offsets.
    /// </exception>
    /// <exception cref="GroupException">
    /// The consumer is not an active member of its group, so the coordinator would reject or
    /// mis-attribute the commit. <see cref="KafkaException.IsRetriable"/> is <see langword="false"/>.
    /// <see cref="KafkaException.ErrorCode"/> is <c>FencedMemberEpoch</c> after the group fenced or
    /// forgot the member (its partitions were reported through <c>OnPartitionsLost</c>) or after the
    /// maximum poll interval elapsed, and <c>StaleMemberEpoch</c> when the coordinator rejected the
    /// member epoch while the member was rejoining. Poll to rejoin the group; offsets consumed
    /// under the lost membership are discarded and not committed.
    /// </exception>
    ValueTask CommitAsync(IEnumerable<TopicPartitionOffset> offsets, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the consumed message's next offset for the automatic commit loop.
    /// Use with <see cref="ConsumerOptions.EnableAutoOffsetStore"/> disabled to store offsets only
    /// after message processing succeeds.
    /// </summary>
    void StoreOffset(ConsumeResult<TKey, TValue> result);

    /// <summary>
    /// Stores a next offset for the automatic commit loop.
    /// </summary>
    /// <remarks>
    /// This method only stages the offset locally. Broker persistence is controlled by automatic
    /// commit or <see cref="CommitAsync(CancellationToken)"/>.
    /// </remarks>
    void StoreOffset(TopicPartitionOffset offset);

    /// <summary>
    /// Gracefully closes the consumer: stops background tasks (heartbeat, auto-commit, prefetch),
    /// notifies <see cref="IPartitionStopListener"/> when configured, commits pending offsets,
    /// leaves the consumer group, and releases resources.
    /// </summary>
    /// <remarks>
    /// <para><b>Optional:</b> Calling <c>CloseAsync</c> explicitly is not required.
    /// <see cref="IAsyncDisposable.DisposeAsync"/> calls <c>CloseAsync</c> automatically if it
    /// has not already been called. Use <c>CloseAsync</c> when you need explicit control over
    /// close timing before disposal — for example, to observe close errors, to ensure a final
    /// commit completes before the <c>await using</c> block exits, or to close with a specific
    /// cancellation token.</para>
    /// <para><b>Idempotent:</b> Safe to call multiple times. Subsequent calls after the first
    /// return immediately with no side effects. It is also safe to call <c>DisposeAsync</c>
    /// after <c>CloseAsync</c> — disposal will detect that close has already completed and
    /// skip the close step.</para>
    /// <para><b>Final:</b> the consumer cannot be used after <c>CloseAsync</c> returns or throws because
    /// it was cancelled or timed out. Reads, commits, offset queries, and subscription and assignment
    /// changes then throw <see cref="ObjectDisposedException"/>. Create a new consumer to read again.
    /// An <see cref="IPartitionStopListener"/> or rebalance callback that runs during the close can
    /// still commit.</para>
    /// <para><b>Leaving the group:</b> the final commit cannot use the whole close budget. When the
    /// coordinator does not answer, the commit is abandoned with up to five seconds (at most half the
    /// budget) still left, and that time goes to the LeaveGroup request, so the rest of the group can
    /// rebalance without waiting out the session timeout. Time is kept back only when a leave will
    /// actually be sent (the member has joined a group). Cancelling close, or its budget running
    /// out, does not drop a leave that has not been sent yet: it still gets that same reserve to
    /// reach the broker, and once it has been sent, close stops waiting for its response.</para>
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous close operation.</returns>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    ValueTask CloseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gracefully closes the consumer using the specified group-membership behavior.
    /// </summary>
    /// <remarks>
    /// The consumer cannot be used afterwards, as described for <see cref="CloseAsync(CancellationToken)"/>.
    /// </remarks>
    /// <param name="options">Close options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous close operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="ConsumerCloseOptions.GroupMembershipOperation"/> is invalid.
    /// </exception>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    ValueTask CloseAsync(ConsumerCloseOptions options, CancellationToken cancellationToken = default);
}
#endif

#if DEKAF_ABSTRACTIONS
/// <summary>
/// Optional capability for allocation-free batch offset storage.
/// </summary>
/// <remarks>
/// Dekaf's built-in consumers implement this interface. The separate capability keeps existing
/// <see cref="IKafkaConsumer{TKey,TValue}"/> implementations binary compatible while
/// <see cref="ConsumerOffsetStoreExtensions"/> provides the batch API on every consumer.
/// Input is validated before any offset is changed. Duplicate topic-partitions use the last entry.
/// A non-negative leader epoch stores or replaces the staged epoch; a negative epoch clears it.
/// Publication is ordered but is not globally atomic relative to concurrent commit snapshots.
/// Storage is local and synchronous; broker persistence remains controlled by automatic commit or
/// <see cref="IKafkaConsumer{TKey,TValue}.CommitAsync(CancellationToken)"/>.
/// </remarks>
public interface IConsumerBatchOffsetStore
{
    /// <summary>Stores next offsets from a span for the automatic commit loop.</summary>
    void StoreOffsets(ReadOnlySpan<TopicPartitionOffset> offsets);

    /// <summary>Stores next offsets from an indexed collection without boxing value-type collections.</summary>
    /// <typeparam name="TOffsets">The indexed collection type.</typeparam>
    /// <param name="offsets">The next offsets to stage.</param>
    void StoreOffsets<TOffsets>(TOffsets offsets)
        where TOffsets : IReadOnlyList<TopicPartitionOffset>;
}

/// <summary>
/// Optional capability exposing a consumer's effective offset-commit configuration.
/// </summary>
/// <remarks>
/// Dekaf's built-in consumers implement this interface. Consumer wrappers can implement it to
/// preserve commit-safety validation performed by processing extensions such as
/// <c>RunPartitionedAsync</c>.
/// A grouped consumer using <see cref="OffsetCommitMode.Auto"/> with automatic offset storage
/// enabled stages offsets based on consume-loop progress; when records are handed to
/// out-of-band workers (as partitioned processing does), that progress no longer proves
/// processing, so offsets could be committed before processing completes.
/// </remarks>
public interface IConsumerCommitConfiguration
{
    /// <summary>Gets whether offsets are committed automatically or explicitly.</summary>
    OffsetCommitMode OffsetCommitMode
    {
        get;
    }

    /// <summary>Gets whether consumed offsets are staged automatically for commit.</summary>
    bool EnableAutoOffsetStore
    {
        get;
    }

    /// <summary>Gets whether the consumer is configured to participate in a consumer group.</summary>
    bool HasConsumerGroup
    {
        get;
    }
}

/// <summary>
/// Optional capability exposing the non-secret settings a consumer was built with.
/// </summary>
/// <remarks>
/// Dekaf's built-in consumers implement this interface. Use it to check a consumer built by
/// someone else's builder callbacks, for example <c>consumer is IConsumerConfigurationInfo info</c>.
/// Credentials and authentication settings are deliberately not exposed.
/// </remarks>
public interface IConsumerConfigurationInfo
{
    /// <summary>Gets the bootstrap servers the consumer connects through.</summary>
    IReadOnlyList<string> BootstrapServers
    {
        get;
    }

    /// <summary>Gets the client id sent to brokers, or <see langword="null"/> when none was set.</summary>
    string? ClientId
    {
        get;
    }

    /// <summary>Gets the consumer group id, or <see langword="null"/> when the consumer has no group.</summary>
    string? GroupId
    {
        get;
    }

    /// <summary>Gets whether any consumer interceptors were configured.</summary>
    bool HasInterceptors
    {
        get;
    }

    /// <summary>Gets whether a record filter was configured.</summary>
    bool HasRecordFilter
    {
        get;
    }
}

/// <summary>
/// Optional capability exposing when a consumer stages offsets for automatic commit.
/// </summary>
/// <remarks>
/// Dekaf's built-in consumers implement this interface. Consumer wrappers used by
/// <c>KafkaConsumerService</c> must expose it when automatic grouped commits are enabled;
/// otherwise the service cannot prove that failed records remain uncommitted and fails closed.
/// </remarks>
public interface IConsumerOffsetStoreTimingConfiguration : IConsumerCommitConfiguration
{
    /// <summary>Gets whether consumed offsets are staged when records are delivered.</summary>
    bool StoresOffsetsOnDelivery
    {
        get;
    }
}

/// <summary>
/// Position and seek operations for a Kafka consumer.
/// </summary>
/// <remarks>
/// <see cref="GetCommittedOffsetAsync"/> and <see cref="GetPosition"/> are safe to call from any
/// thread while a read is pending. <see cref="Seek"/>, <see cref="SeekToBeginning"/> and
/// <see cref="SeekToEnd"/> are not: they use the fetched records that the read uses, so the read or
/// the call can throw. To make one of these calls from another thread, cancel the read, wait for it
/// to end, make the call, and start a new read. A rebalance callback can make all of these calls
/// during a read.
/// </remarks>
public interface IConsumerPositions
{
    /// <summary>
    /// Gets the committed offset for a partition.
    /// </summary>
    /// <remarks>
    /// The method asks the group coordinator on each call, so the result includes commits by other
    /// consumers, transactions and admin clients. It is <see langword="null"/> when the partition
    /// has no committed offset or the consumer has no group ID.
    /// </remarks>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    ValueTask<long?> GetCommittedOffsetAsync(TopicPartition partition, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the current position (next offset to consume) for a partition.
    /// In auto-commit mode, reflects the last fully-processed batch boundary;
    /// for per-message accuracy, use manual commit mode.
    /// Returns <see langword="null"/> when the partition has no position yet, including after
    /// <c>SeekToBeginning</c> or <c>SeekToEnd</c> until the consumer resolves the seek to an offset.
    /// </summary>
    long? GetPosition(TopicPartition partition);

    /// <summary>
    /// Seeks to a specific offset.
    /// </summary>
    void Seek(TopicPartitionOffset offset);

    /// <summary>
    /// Seeks to the beginning of partitions: the log start offset, which is greater than 0 once
    /// retention or DeleteRecords has removed records. The offset is resolved before the next fetch.
    /// </summary>
    /// <param name="partitions">
    /// The partitions to move. Without partitions, or with an empty array, the call moves every
    /// partition assigned at the time of the call, and does nothing when none is assigned. In a
    /// partitions-assigned callback this includes the partitions that the callback announced.
    /// </param>
    void SeekToBeginning(params TopicPartition[] partitions);

    /// <summary>
    /// Seeks to the end of partitions. The offset is resolved before the next fetch.
    /// </summary>
    /// <param name="partitions">
    /// The partitions to move. Without partitions, or with an empty array, the call moves every
    /// partition assigned at the time of the call, and does nothing when none is assigned. In a
    /// partitions-assigned callback this includes the partitions that the callback announced.
    /// </param>
    void SeekToEnd(params TopicPartition[] partitions);
}

/// <summary>
/// Bulk committed-offset lookup capability for a Kafka consumer.
/// </summary>
public interface IConsumerCommittedOffsets
{
    /// <summary>
    /// Gets the committed offsets for the requested partitions in one coordinator request.
    /// </summary>
    /// <remarks>
    /// The returned values include committed leader epochs. Partitions without a committed
    /// offset are absent from the returned dictionary.
    /// </remarks>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    ValueTask<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>> GetCommittedOffsetsAsync(
        IReadOnlyCollection<TopicPartition> partitions,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional capability for reading the current lag of assigned consumer partitions.
/// </summary>
/// <remarks>
/// Dekaf's built-in consumers implement this interface. The separate capability keeps existing
/// <see cref="IKafkaConsumer{TKey,TValue}"/> implementations binary compatible while
/// <c>ConsumerFacetExtensions</c> provides the API on every consumer.
/// These methods are safe to call from any thread while a read is pending.
/// </remarks>
public interface IConsumerLag
{
    /// <summary>
    /// Gets cached lag for an assigned partition without performing network I/O.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="null"/> when the partition is not assigned, its position has not
    /// been initialized, or no isolation-visible end offset has been cached. The cached end offset
    /// can be stale until a fetch response or <see cref="QueryCurrentLagAsync"/> refreshes it.
    /// A concurrent assignment publication can also make an otherwise available read transiently
    /// return <see langword="null"/>; retry to read the newly published assignment snapshot.
    /// </remarks>
    long? GetCurrentLag(TopicPartition partition);

    /// <summary>
    /// Queries the broker for the current isolation-visible end offset and returns lag for an
    /// assigned partition.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="null"/> without network I/O when the partition is not assigned or its
    /// position has not been initialized. Lag is never negative when the position is beyond the
    /// current end offset.
    /// </remarks>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    ValueTask<long?> QueryCurrentLagAsync(
        TopicPartition partition,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Assignment and pause/resume operations for a Kafka consumer.
/// </summary>
/// <remarks>
/// <see cref="Assignment"/>, <see cref="Paused"/>, <see cref="Pause"/> and <see cref="Resume"/> are
/// safe to use from any thread while a read is pending. <see cref="Assign"/>, <see cref="Unassign"/>,
/// <see cref="IncrementalAssign"/> and <see cref="IncrementalUnassign"/> are not: they discard
/// fetched records that the read uses, so the read can throw. To change the assignment from another
/// thread, cancel the read, wait for it to end, change the assignment, and start a new read.
/// </remarks>
public interface IConsumerPartitions
{
    /// <summary>
    /// Gets the current assignment.
    /// </summary>
    TopicPartitionSet Assignment
    {
        get;
    }

    /// <summary>
    /// Gets the paused partitions.
    /// </summary>
    TopicPartitionSet Paused
    {
        get;
    }

    /// <summary>
    /// Manually assigns partitions.
    /// </summary>
    /// <remarks>
    /// Replaces any subscription. A consumer that has joined its group leaves it, as
    /// <see cref="IKafkaConsumer{TKey, TValue}.Unsubscribe"/> does. Commits of the manually
    /// assigned partitions wait for that leave and are then sent without a member identity, as
    /// for any consumer that does not use group management.
    /// Partitions that were already assigned keep their position and pause state: they continue
    /// after the last record returned.
    /// </remarks>
    void Assign(params TopicPartition[] partitions);

    /// <summary>
    /// Unassigns all manually assigned partitions.
    /// </summary>
    /// <remarks>
    /// Use it only on a consumer with a manual assignment (<see cref="Assign"/> or
    /// <see cref="IncrementalAssign"/>). The group coordinator owns a subscribed consumer's
    /// assignment, so this method throws while the consumer is subscribed to topics, a filter,
    /// or a pattern. Call <see cref="IKafkaConsumer{TKey, TValue}.Unsubscribe"/> to leave the group
    /// and release its assignment instead. KIP-848 group assignments are applied automatically;
    /// do not call this method from a rebalance callback to release a group assignment.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The consumer is subscribed to topics, a filter, or a pattern.</exception>
    void Unassign();

    /// <summary>
    /// Manually adds partitions to the current assignment.
    /// Unlike <see cref="Assign"/>, does not replace the partitions already assigned.
    /// A non-negative offset for an already-assigned partition restarts delivery at that offset.
    /// </summary>
    /// <remarks>
    /// This is a manual-assignment operation, not a way to accept a group assignment. Like
    /// <see cref="Assign"/>, it replaces any subscription, and a consumer that has joined its group
    /// leaves it, as <see cref="IKafkaConsumer{TKey, TValue}.Unsubscribe"/> does. The group then
    /// moves every partition the member owned to other members. Do not call it from a rebalance
    /// callback: the consumer applies the assignments the group coordinator sends automatically.
    /// </remarks>
    /// <param name="partitions">The partitions to add with optional starting offsets.</param>
    void IncrementalAssign(IEnumerable<TopicPartitionOffset> partitions);

    /// <summary>
    /// Manually removes partitions from the current assignment.
    /// Unlike <see cref="Unassign"/>, only removes the specified partitions.
    /// </summary>
    /// <remarks>
    /// Use it only on a consumer with a manual assignment (<see cref="Assign"/> or
    /// <see cref="IncrementalAssign"/>). It does not release partitions to the group: the group
    /// coordinator owns the assignment of a subscribed consumer, so this method throws while the
    /// consumer is subscribed rather than drop partitions the coordinator still assigns to it.
    /// </remarks>
    /// <param name="partitions">The partitions to remove.</param>
    /// <exception cref="InvalidOperationException">The consumer is subscribed to topics or a pattern.</exception>
    void IncrementalUnassign(IEnumerable<TopicPartition> partitions);

    /// <summary>
    /// Pauses consumption from partitions.
    /// </summary>
    /// <remarks>
    /// Records already fetched for a paused partition are retained but suppressed by
    /// <see cref="IKafkaConsumer{TKey,TValue}.ConsumeOneAsync"/>,
    /// <see cref="IKafkaConsumer{TKey,TValue}.ConsumeAsync"/>,
    /// <see cref="IKafkaConsumer{TKey,TValue}.ConsumeBatchAsync"/>, and
    /// <see cref="IKafkaConsumer{TKey,TValue}.ConsumeRawBatchAsync"/> until
    /// <see cref="Resume"/> is called. Records whose final delivery check completed before
    /// a concurrent pause belong to the in-progress consume operation; the pause applies
    /// at the next record-delivery boundary. If pause wins the final delivery check after
    /// deserialization or interceptor execution, the suppressed record is replayed after
    /// resume; deserializers and interceptors must therefore tolerate repeated execution.
    /// </remarks>
    void Pause(params TopicPartition[] partitions);

    /// <summary>
    /// Resumes consumption from partitions.
    /// </summary>
    /// <remarks>
    /// Preserved prefetched records are delivered in their original per-partition order
    /// and retain their original offsets.
    /// </remarks>
    void Resume(params TopicPartition[] partitions);
}

/// <summary>
/// Offset lookup operations for a Kafka consumer.
/// </summary>
public interface IConsumerOffsets
{
    /// <summary>
    /// Look up the offsets for the given partitions by timestamp.
    /// The returned offset for each partition is the earliest offset whose timestamp is greater than or equal to the given timestamp.
    /// </summary>
    /// <param name="timestampsToSearch">The partitions and timestamps to search for. Must not be null.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// A dictionary with an entry for every requested topic-partition: the offset of the first message with timestamp greater than or equal to the target timestamp.
    /// If no such message exists, the offset will be -1.
    /// If the input collection is empty, an empty dictionary is returned.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="timestampsToSearch"/> is null.</exception>
    /// <exception cref="KafkaException">
    /// The lookup failed for a requested partition. When a partition still has no leader after the
    /// retries, for example because it does not exist, the error code is
    /// <see cref="Protocol.ErrorCode.LeaderNotAvailable"/> and the message names the partition.
    /// No offsets are returned for the other partitions.
    /// </exception>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    /// <remarks>
    /// This method uses the Kafka ListOffsets API (API Key 2).
    /// Special timestamp values: -1 (latest offset), -2 (earliest offset).
    /// Use <see cref="TopicPartitionTimestamp.Latest"/> and <see cref="TopicPartitionTimestamp.Earliest"/> constants.
    /// </remarks>
    ValueTask<IReadOnlyDictionary<TopicPartition, long>> GetOffsetsForTimesAsync(
        IEnumerable<TopicPartitionTimestamp> timestampsToSearch,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the cached watermark offsets (low and high) for a partition.
    /// The watermarks are updated from fetch responses as records are consumed.
    /// Returns null if no watermark data is cached for the partition.
    /// </summary>
    /// <remarks>
    /// After unassignment, the last snapshot remains available until 256 newer
    /// unassigned snapshots are retained. Assigning the partition again invalidates
    /// its retained snapshot immediately.
    /// </remarks>
    /// <param name="topicPartition">The topic partition to get watermarks for.</param>
    /// <returns>The cached watermark offsets, or null if not available.</returns>
    WatermarkOffsets? GetWatermarkOffsets(TopicPartition topicPartition);

    /// <summary>
    /// Queries the cluster for current watermark offsets (low and high) for a partition.
    /// This makes network requests to fetch the latest offsets from the broker.
    /// </summary>
    /// <param name="topicPartition">The topic partition to query watermarks for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The current watermark offsets from the cluster.</returns>
    /// <exception cref="KafkaTimeoutException">
    /// The operation exceeds <see cref="ConsumerOptions.DefaultApiTimeoutMs"/>.
    /// </exception>
    ValueTask<WatermarkOffsets> QueryWatermarkOffsetsAsync(
        TopicPartition topicPartition,
        CancellationToken cancellationToken = default);
}
#endif

#if !DEKAF_ABSTRACTIONS
/// <summary>
/// Result of consuming a message.
/// This is a struct to avoid heap allocations in the hot path.
/// Key and Value are deserialized eagerly during construction to avoid storing deserializer references.
/// Timestamp is computed on demand from stored Unix milliseconds to avoid per-message DateTimeOffset construction.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public readonly struct ConsumeResult<TKey, TValue>
{
    private const int DeferredHeaderSnapshot = -1;
    private const int CallerOwnedHeaders = -2;

    // _headerState packs three values into one int so a result carries no padding:
    // bits 0-27 hold the signed header count (negative values are the sentinels above), bits
    // 28-29 the flags, and bits 30-31 the timestamp type (-1..1, sign-extended on read). The
    // all-zero default is zero headers, no flags and TimestampType.CreateTime. Record parsing
    // caps the header count at Record.MaxReasonableHeaderCount, far below the 28-bit range.
    private const int HeaderCountBits = 28;
    private const int HeaderCountMask = (1 << HeaderCountBits) - 1;
    private const int PartitionEofFlag = 1 << HeaderCountBits;
    private const int NullKeyFlag = 2 << HeaderCountBits;
    private const int FlagsMask = PartitionEofFlag | NullKeyFlag;
    private const int TimestampTypeShift = 30;
    internal const int MaxPooledHeaderCount = HeaderCountMask >> 1;

    // Thread-local reusable SerializationContext to avoid per-deserialization allocations
    // Since SerializationContext contains reference types (Topic, Headers), copying it
    // involves copying those references. Using ThreadStatic avoids repeated struct creation.
    //
    // ThreadStatic initialization: Default struct initialization (all fields = null/default) is safe.
    // The struct is updated via property setters before each use, so initial null values don't matter.
    // Reference type fields (string Topic, Headers? Headers) start as null and are explicitly set
    // before passing to deserializers, avoiding any uninitialized state issues.
    [ThreadStatic]
    private static SerializationContext s_threadSerializationContext;

    [ThreadStatic]
    private static Headers? s_threadCallerOwnedSerializationHeaders;

    // Store raw Unix milliseconds instead of DateTimeOffset to avoid per-message
    // DateTimeOffset.FromUnixTimeMilliseconds() construction in the consume loop.
    // The DateTimeOffset is computed on demand via the Timestamp property.
    private readonly long _timestampMs;
    // Header sources are mutually exclusive: a borrowed Header[] or a caller-owned list.
    // A negative count distinguishes caller-owned headers when raw payloads still retain a fetch.
    private readonly IReadOnlyList<Header>? _headerSource;
    private readonly int _headerState;
    private readonly PendingFetchData? _headerOwner;
    private readonly int _headerGeneration;
    // The generation of the fetch the record was delivered from (0 when not from a fetch). Equal
    // to _headerGeneration until an interceptor replaces the result: a replacement keeps its own
    // header owner and generation as a pair (its headers may borrow another live fetch), and the
    // delivered record's fetch identity stays here.
    private readonly int _fetchGeneration;
    private readonly PackedProcessingEpoch _leaderEpoch;

    /// <summary>
    /// The generation of the fetch the record was delivered from, or 0 for a result that was not
    /// (a constructed result). Fetch generations are ordered, so the consumer can tell a record
    /// fetched before its partition was assigned again. Replacement results (interceptors) carry
    /// the original's.
    /// </summary>
    internal int FetchGeneration => _fetchGeneration;

    /// <summary>
    /// The full 64-bit generation of the fetch the record was delivered from, or 0 when unknown.
    /// Read from the fetch while it is still in that use (exact at any distance); after the fetch
    /// was disposed or reused, expanded from the 32 bits the result keeps (exact for a result
    /// within 2^32 generations of the current one). One field read on top of the result's own in
    /// the common case; never allocates.
    /// </summary>
    /// <summary>
    /// The ownership start the record's fetch was created under, while the fetch is still in that
    /// use. False when unknown (not from a fetch, or the fetch was released or reused).
    /// </summary>
    internal bool TryResolveFetchOwnershipStart(out long ownershipStart)
    {
        ownershipStart = 0;
        return _fetchGeneration != 0
               && _headerOwner is { } owner
               && owner.TryGetOwnershipStart(_fetchGeneration, out ownershipStart)
               && ownershipStart != 0;
    }

    /// <summary>
    /// <see cref="ResolveFetchGeneration()"/>, and with it the ownership start the record's fetch
    /// was created under (0 when unknown), from one check of the fetch.
    /// </summary>
    internal long ResolveFetchGeneration(out long ownershipStart)
    {
        ownershipStart = 0;
        int headerGeneration = _fetchGeneration;
        if (headerGeneration == 0)
        {
            return 0;
        }

        if (_headerOwner is { } owner && owner.TryGetFetchGeneration(headerGeneration, out long fetchGeneration, out ownershipStart))
        {
            return fetchGeneration;
        }

        ownershipStart = 0;
        return PendingFetchData.ExpandFetchGeneration(headerGeneration);
    }

    internal long ResolveFetchGeneration()
    {
        int headerGeneration = _fetchGeneration;
        if (headerGeneration == 0)
        {
            return 0;
        }

        return _headerOwner is { } owner && owner.TryGetFetchGeneration(headerGeneration, out long fetchGeneration)
            ? fetchGeneration
            : PendingFetchData.ExpandFetchGeneration(headerGeneration);
    }

    // Stamped before channel publication. The index shares the epoch's eight-byte storage;
    // completion ownership remains independent of borrowed fetch storage.
    internal int ProcessingIndex
    {
        get
        {
            return _leaderEpoch.Index;
        }
        init
        {
            _leaderEpoch = _leaderEpoch.WithIndex(value);
        }
    }
    internal OffsetCompletionBatch? ProcessingBatch
    {
        get; init;
    }

    // The fetch owns both the raw deserializer input and lazy headers. Reuse its existing
    // reference instead of enlarging every result or allocating a per-record lease.
    internal PendingFetchData? RetainStorage()
    {
        _headerOwner?.RetainForProcessing();
        return _headerOwner;
    }

    internal void ReleaseStorage()
    {
        _headerOwner?.ReleaseAfterProcessing();
    }

    // Partitioned completion uses the delivered record's broker identity. Interceptors
    // may replace payload metadata, but cannot redirect routing or committed progress.
    internal ConsumeResult<TKey, TValue> WithBrokerIdentityFrom(in ConsumeResult<TKey, TValue> original)
    {
        return new(this, in original);
    }

    private ConsumeResult(in ConsumeResult<TKey, TValue> replacement, in ConsumeResult<TKey, TValue> original)
    {
        this = replacement;
        Topic = original.Topic;
        Partition = original.Partition;
        Offset = original.Offset;
        // The fetch identity, like the broker identity, is the delivered record's. The header
        // owner and generation stay the replacement's pair: its headers may borrow another fetch.
        // A replacement from another fetch resolves the original's generation through the 32-bit
        // expansion (its owner is a different fetch), and its ownership start from the consumer.
        _fetchGeneration = original._fetchGeneration;
        _leaderEpoch = original._leaderEpoch.WithIndex(replacement.ProcessingIndex);
        _headerState = (replacement._headerState & ~PartitionEofFlag) | (original._headerState & PartitionEofFlag);
    }

    private ConsumeResult(in ConsumeResult<TKey, TValue> result, int fetchGeneration)
    {
        this = result;
        _fetchGeneration = fetchGeneration;
    }

    /// <summary>
    /// The record a deserializer rejected, with its coordinates, headers and fetch identity. Its
    /// key and value are the types' defaults. Failure path only.
    /// </summary>
    internal static ConsumeResult<TKey, TValue> CreateUndeserialized(RecordDeserializationException exception)
    {
        var result = new ConsumeResult<TKey, TValue>(
            exception.TopicPartition.Topic,
            exception.TopicPartition.Partition,
            exception.Offset,
            key: default,
            value: default!,
            exception.Headers,
            exception.TimestampMs,
            exception.TimestampType,
            exception.LeaderEpoch,
            isKeyNull: exception.KeyData is null);
        return new ConsumeResult<TKey, TValue>(in result, exception.FetchGeneration);
    }

    // A replacement may still borrow the original key/value memory. Preserve the
    // fetch owner so partitioned handlers can retain that storage while queued.
    internal static void PreserveStorageOwner(
        ref ConsumeResult<TKey, TValue> replacement, in ConsumeResult<TKey, TValue> original)
    {
        if (replacement._headerOwner is null && original._headerOwner is { } owner)
        {
            replacement = new(replacement, owner, original._headerGeneration, original._fetchGeneration);
        }
    }

    private ConsumeResult(
        in ConsumeResult<TKey, TValue> replacement, PendingFetchData owner, int headerGeneration, int fetchGeneration)
    {
        this = replacement;
        _headerOwner = owner;
        // The replacement's headers are caller-owned (below), so the owner only retains storage.
        _headerGeneration = headerGeneration;
        _fetchGeneration = fetchGeneration;
        if (PooledHeaderCount != DeferredHeaderSnapshot)
        {
            _headerState = (_headerState & ~HeaderCountMask) | (CallerOwnedHeaders & HeaderCountMask);
        }
    }

    /// <summary>
    /// Creates a new ConsumeResult with eager deserialization.
    /// Deserializes key and value immediately to avoid storing deserializer references in the struct.
    /// Constructed results have no partition completion ownership. MarkProcessed accepts only
    /// records delivered by the same manual partition processing context.
    /// </summary>
    public ConsumeResult(
        string topic,
        int partition,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        IReadOnlyList<Header>? headers,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        IDeserializer<TKey>? keyDeserializer,
        IDeserializer<TValue>? valueDeserializer,
        bool isPartitionEof = false)
        : this(
            topic,
            partition,
            offset,
            keyData,
            isKeyNull,
            valueData,
            isValueNull,
            headers,
            pooledHeaders: null,
            pooledHeaderCount: 0,
            headerOwner: null,
            headerGeneration: 0,
            timestampMs,
            timestampType,
            leaderEpoch,
            keyDeserializer,
            valueDeserializer,
            isPartitionEof)
    {
    }

    internal ConsumeResult(
        string topic,
        int partition,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        PendingFetchData headerOwner,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        IDeserializer<TKey>? keyDeserializer,
        IDeserializer<TValue>? valueDeserializer)
        : this(
            topic,
            partition,
            offset,
            keyData,
            isKeyNull,
            valueData,
            isValueNull,
            headers: null,
            pooledHeaders,
            pooledHeaderCount,
            headerOwner,
            headerOwner.HeaderGeneration,
            timestampMs,
            timestampType,
            leaderEpoch,
            keyDeserializer,
            valueDeserializer,
            isPartitionEof: false)
    {
    }

    /// <summary>
    /// Creates a ConsumeResult from already-deserialized key and value. Used by the asynchronous
    /// deserialization path (<see cref="IAsyncDeserializer{T}"/>), where deserialization is awaited
    /// before the result is constructed and therefore cannot run in this eager constructor.
    /// </summary>
    internal ConsumeResult(
        string topic,
        int partition,
        long offset,
        TKey? key,
        TValue value,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        PendingFetchData headerOwner,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        bool isKeyNull = false)
    {
        Topic = topic;
        Partition = partition;
        Offset = offset;
        Key = key;
        Value = value;
        _headerSource = pooledHeaders;
        _headerState = PackHeaderState(pooledHeaderCount, timestampType, isKeyNull ? NullKeyFlag : 0);
        _headerOwner = headerOwner;
        _headerGeneration = headerOwner.HeaderGeneration;
        _fetchGeneration = _headerGeneration;
        _timestampMs = timestampMs;
        _leaderEpoch = PackedProcessingEpoch.FromEpoch(leaderEpoch);
    }

    /// <summary>
    /// Creates a ConsumeResult from already-deserialized key and value with caller-owned headers.
    /// Used by in-memory test doubles running an <see cref="IAsyncDeserializer{T}"/>, which await
    /// deserialization before construction and have no pooled fetch buffers to reference.
    /// </summary>
    internal ConsumeResult(
        string topic,
        int partition,
        long offset,
        TKey? key,
        TValue value,
        IReadOnlyList<Header>? headers,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        bool deferHeaderSnapshot = false,
        bool isKeyNull = false)
    {
        Topic = topic;
        Partition = partition;
        Offset = offset;
        Key = key;
        Value = value;
        _headerSource = headers;
        _headerState = PackHeaderState(
            deferHeaderSnapshot ? DeferredHeaderSnapshot : 0,
            timestampType,
            isKeyNull ? NullKeyFlag : 0);
        _headerOwner = null;
        _headerGeneration = 0;
        _fetchGeneration = 0;
        _timestampMs = timestampMs;
        _leaderEpoch = PackedProcessingEpoch.FromEpoch(leaderEpoch);
    }

    private ConsumeResult(
        string topic,
        int partition,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        IReadOnlyList<Header>? headers,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        PendingFetchData? headerOwner,
        int headerGeneration,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        IDeserializer<TKey>? keyDeserializer,
        IDeserializer<TValue>? valueDeserializer,
        bool isPartitionEof)
    {
        Topic = topic;
        Partition = partition;
        Offset = offset;
        _headerSource = headers ?? pooledHeaders;
        _headerState = PackHeaderState(
            pooledHeaderCount,
            timestampType,
            (isPartitionEof ? PartitionEofFlag : 0) | (isKeyNull ? NullKeyFlag : 0));
        _headerOwner = headerOwner;
        _headerGeneration = headerGeneration;
        _fetchGeneration = headerGeneration;
        _timestampMs = timestampMs;
        _leaderEpoch = PackedProcessingEpoch.FromEpoch(leaderEpoch);

        // Resolve the thread-static address once; each direct field access otherwise
        // emits another TLS lookup before setting or copying the context.
        ref SerializationContext serializationContext = ref s_threadSerializationContext;
        // With no caller-owned headers, both dispatch paths receive the same
        // null header context. Avoid repeated capability checks on borrowed records.
        bool keyUsesCallerOwnedHeaders = headers is not null && keyDeserializer is not null
                                        && RecordHeaderDeserializer.UsesCallerOwnedHeaders(keyDeserializer);
        bool valueUsesCallerOwnedHeaders = headers is not null && valueDeserializer is not null
                                          && RecordHeaderDeserializer.UsesCallerOwnedHeaders(valueDeserializer);
        Headers? serializationHeaders = headers is not null
                                   && (keyUsesCallerOwnedHeaders || valueUsesCallerOwnedHeaders)
            ? GetCallerOwnedSerializationHeaders(headers)
            : null;

        // Eagerly deserialize to avoid storing deserializer references (saves 16 bytes per struct)
        if (isPartitionEof || keyDeserializer is null)
        {
            Key = default;
        }
        else if (isKeyNull)
        {
            // Null keys return default directly — TKey? is nullable so no deserializer call needed
            Key = default;
        }
        else
        {
            serializationContext.Topic = topic;
            serializationContext.Component = SerializationComponent.Key;
            serializationContext.Headers = keyUsesCallerOwnedHeaders ? serializationHeaders : null;
            serializationContext.KeyData = ReadOnlyMemory<byte>.Empty;
            serializationContext.IsNull = false;

            Key = keyUsesCallerOwnedHeaders
                ? RecordHeaderDeserializer.DeserializeCallerOwned(keyDeserializer, keyData, serializationContext)
                : keyDeserializer.Deserialize(keyData, serializationContext);
        }

        if (isPartitionEof || valueDeserializer is null)
        {
            Value = default!;
        }
        else
        {
            serializationContext.Topic = topic;
            serializationContext.Component = SerializationComponent.Value;
            serializationContext.Headers = valueUsesCallerOwnedHeaders ? serializationHeaders : null;
            serializationContext.KeyData = SerializationContext.NormalizeKeyData(keyData, isKeyNull);
            serializationContext.IsNull = isValueNull;

            ReadOnlyMemory<byte> deserializationData = isValueNull ? ReadOnlyMemory<byte>.Empty : valueData;
            Value = valueUsesCallerOwnedHeaders
                ? RecordHeaderDeserializer.DeserializeCallerOwned(
                    valueDeserializer,
                    deserializationData,
                    serializationContext)
                : valueDeserializer.Deserialize(deserializationData, serializationContext);
        }
    }

    internal static ConsumeResult<TKey, TValue> CreateWithHeaderRouting(
        string topic,
        int partition,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        in RecordHeaderRoutingLookup headerRouting,
        PendingFetchData headerOwner,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        Headers? headerWorkspace,
        IDeserializer<TKey>? keyDeserializer,
        IDeserializer<TValue>? valueDeserializer)
    {
        ref SerializationContext serializationContext = ref s_threadSerializationContext;
        if (headerWorkspace is not null)
        {
            headerRouting.CopyTo(headerWorkspace);
        }

        Headers? materializedHeaders = headerWorkspace;
        TKey? key = default;
        if (!isKeyNull && keyDeserializer is not null)
        {
            serializationContext.Topic = topic;
            serializationContext.Component = SerializationComponent.Key;
            serializationContext.Headers = headerRouting.KeyRequiresMaterializedHeaders
                ? materializedHeaders
                : null;
            serializationContext.KeyData = ReadOnlyMemory<byte>.Empty;
            serializationContext.IsNull = false;
            key = RecordHeaderDeserializer.Deserialize(
                keyDeserializer,
                keyData,
                serializationContext,
                in headerRouting);
        }

        TValue value = default!;
        if (valueDeserializer is not null)
        {
            serializationContext.Topic = topic;
            serializationContext.Component = SerializationComponent.Value;
            serializationContext.Headers = headerRouting.ValueRequiresMaterializedHeaders
                ? materializedHeaders
                : null;
            serializationContext.KeyData = SerializationContext.NormalizeKeyData(keyData, isKeyNull);
            serializationContext.IsNull = isValueNull;
            value = RecordHeaderDeserializer.Deserialize(
                valueDeserializer,
                isValueNull ? ReadOnlyMemory<byte>.Empty : valueData,
                serializationContext,
                in headerRouting);
        }

        return new ConsumeResult<TKey, TValue>(
            topic,
            partition,
            offset,
            key,
            value,
            pooledHeaders,
            pooledHeaderCount,
            headerOwner,
            timestampMs,
            timestampType,
            leaderEpoch,
            isKeyNull);
    }

    internal static ConsumeResult<TKey, TValue> CreateWithCallerOwnedHeaders(
        string topic,
        int partition,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        IReadOnlyList<Header> headers,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        bool deferHeaderSnapshot)
    {
        return new(
            topic,
            partition,
            offset,
            keyData,
            isKeyNull,
            valueData,
            isValueNull,
            headers,
            pooledHeaders: null,
            pooledHeaderCount: deferHeaderSnapshot && headers.Count != 0
                ? DeferredHeaderSnapshot
                : 0,
            headerOwner: null,
            headerGeneration: 0,
            timestampMs,
            timestampType,
            leaderEpoch,
            keyDeserializer,
            valueDeserializer,
            isPartitionEof: false);
    }

    internal static DeserializationExceptionOrigin LastDeserializationOrigin
        => s_threadSerializationContext.Component == SerializationComponent.Key
            ? DeserializationExceptionOrigin.Key
            : DeserializationExceptionOrigin.Value;

    internal static Headers GetCallerOwnedSerializationHeaders(IReadOnlyList<Header> headers)
    {
        Headers serializationHeaders = s_threadCallerOwnedSerializationHeaders ??= new Headers(headers.Count);
        serializationHeaders.Clear();
        for (int index = 0; index < headers.Count; index++)
        {
            serializationHeaders.Add(headers[index]);
        }

        return serializationHeaders;
    }

    internal static RecordDeserializationException CreateDeserializationException(
        DeserializationExceptionOrigin origin,
        string topic,
        int partition,
        long offset,
        long timestampMs,
        TimestampType timestampType,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        IReadOnlyList<Header>? headers,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        Exception innerException)
    {
        var topicPartition = new TopicPartition(topic, partition);
        return headers is not null
            ? new RecordDeserializationException(
                origin,
                topicPartition,
                offset,
                timestampMs,
                timestampType,
                isKeyNull ? (ReadOnlyMemory<byte>?)null : keyData,
                isValueNull ? (ReadOnlyMemory<byte>?)null : valueData,
                headers,
                innerException)
            : new RecordDeserializationException(
                origin,
                topicPartition,
                offset,
                timestampMs,
                timestampType,
                keyData,
                isKeyNull,
                valueData,
                isValueNull,
                pooledHeaders,
                pooledHeaderCount,
                innerException);
    }

    /// <summary>
    /// Creates a partition EOF result (no message data).
    /// This is primarily used internally by the consumer when EnablePartitionEof is true.
    /// </summary>
    /// <param name="topic">The topic name.</param>
    /// <param name="partition">The partition index.</param>
    /// <param name="offset">The current offset position.</param>
    /// <returns>A ConsumeResult with IsPartitionEof set to true.</returns>
#pragma warning disable CA1000 // Do not declare static members on generic types - factory method pattern
    public static ConsumeResult<TKey, TValue> CreatePartitionEof(string topic, int partition, long offset)
#pragma warning restore CA1000
    {
        return new ConsumeResult<TKey, TValue>(topic, partition, offset);
    }

    private ConsumeResult(string topic, int partition, long offset)
    {
        Topic = topic;
        Partition = partition;
        Offset = offset;
        Key = default;
        Value = default!;
        _headerSource = null;
        _headerState = PackHeaderState(0, TimestampType.NotAvailable, PartitionEofFlag);
        _headerOwner = null;
        _headerGeneration = 0;
        _fetchGeneration = 0;
        _timestampMs = 0;
        _leaderEpoch = default;
    }

    /// <summary>
    /// The topic.
    /// </summary>
    public string Topic
    {
        get;
    }

    /// <summary>
    /// The partition.
    /// </summary>
    public int Partition
    {
        get;
    }

    /// <summary>
    /// The offset.
    /// </summary>
    public long Offset
    {
        get;
    }

    /// <summary>
    /// The deserialized key.
    /// </summary>
    public TKey? Key
    {
        get;
    }

    /// <summary>
    /// The deserialized value.
    /// </summary>
    public TValue Value
    {
        get;
    }

    /// <summary>
    /// The message headers. Empty if the record has no headers; never null.
    /// Borrowed header storage, including header values, is copied when the returned list is first
    /// indexed or enumerated. If a result is retained beyond the consume loop, index or enumerate
    /// the list before the owning fetch batch is disposed, then retain that list: it is a safe
    /// snapshot that stays valid after the fetch is released.
    /// </summary>
    public IReadOnlyList<Header> Headers
    {
        get
        {
            int pooledHeaderCount = PooledHeaderCount;
            if (_headerOwner is null || pooledHeaderCount < 0)
            {
                if (_headerSource is not { } headers)
                {
                    return Array.Empty<Header>();
                }

                return pooledHeaderCount == DeferredHeaderSnapshot
                    ? LazyConsumeHeaders.CreateSnapshot(headers)
                    : headers;
            }

            return LazyConsumeHeaders.Create(
                (Header[]?)_headerSource,
                pooledHeaderCount,
                _headerOwner,
                _headerGeneration);
        }
    }

    /// <summary>
    /// Finds the first header with the specified key without copying or allocating.
    /// Unlike <see cref="Headers"/>, the returned header is not a snapshot: for a record from a fetch,
    /// its key and value borrow the fetch's storage and stay valid only until the owning fetch batch
    /// is disposed (the consumer advances past the batch). Copy the value, or use <see cref="Headers"/>,
    /// to keep it longer. Check <see cref="Header.IsValueNull"/> to distinguish a null value from an
    /// empty one.
    /// </summary>
    /// <param name="key">The header key to find.</param>
    /// <param name="header">The first header with <paramref name="key"/>, or default when none matches.</param>
    /// <returns><see langword="true"/> when a header with <paramref name="key"/> exists.</returns>
    /// <exception cref="ObjectDisposedException">The owning fetch batch was already disposed.</exception>
    public bool TryGetHeader(string key, out Header header)
    {
        int pooledHeaderCount = PooledHeaderCount;
        if (_headerOwner is null || pooledHeaderCount < 0)
        {
            if (_headerSource is { } headers)
            {
                int count = headers.Count;
                for (int index = 0; index < count; index++)
                {
                    Header candidate = headers[index];
                    if (string.Equals(candidate.Key, key, StringComparison.Ordinal))
                    {
                        header = candidate;
                        return true;
                    }
                }
            }

            header = default;
            return false;
        }

        header = default;
        if (_headerSource is not Header[] pooledHeaders || pooledHeaderCount == 0)
        {
            return false;
        }

        LazyConsumeHeaders.ThrowIfStale(_headerOwner, _headerGeneration);
        bool found = false;
        foreach (ref readonly Header candidate in pooledHeaders.AsSpan(0, pooledHeaderCount))
        {
            if (string.Equals(candidate.Key, key, StringComparison.Ordinal))
            {
                header = candidate;
                found = true;
                break;
            }
        }

        // The pooled header array is reused by the next fetch; a read that raced with disposal may
        // have seen another record's headers.
        LazyConsumeHeaders.ThrowIfStale(_headerOwner, _headerGeneration);
        return found;
    }

    /// <summary>
    /// The message timestamp as a DateTimeOffset.
    /// Computed on demand from the stored Unix milliseconds to avoid per-message construction overhead.
    /// </summary>
    public DateTimeOffset Timestamp => DateTimeOffset.FromUnixTimeMilliseconds(_timestampMs);

    /// <summary>
    /// The message timestamp as raw Unix milliseconds since epoch.
    /// Prefer this over <see cref="Timestamp"/> in hot paths to avoid DateTimeOffset construction.
    /// </summary>
    public long TimestampMs => _timestampMs;

    /// <summary>
    /// The timestamp type.
    /// </summary>
    public TimestampType TimestampType => (TimestampType)(_headerState >> TimestampTypeShift);

    /// <summary>
    /// The leader epoch.
    /// </summary>
    public int? LeaderEpoch => _leaderEpoch.LeaderEpoch;

    /// <summary>
    /// Indicates whether this result represents a partition end-of-file (EOF) event.
    /// When true, the consumer has reached the end of the partition (caught up to the high watermark,
    /// or to the last stable offset under read_committed).
    /// Key and Value will be default when this is true.
    /// </summary>
    public bool IsPartitionEof => (_headerState & PartitionEofFlag) != 0;

    // A value-type key's default value cannot distinguish a null key from empty bytes.
    /// <summary>
    /// Gets whether the Kafka record had a null key, distinct from a non-null key
    /// deserialized as an empty value or null. Preserve this flag when an interceptor
    /// constructs a replacement result without changing its key.
    /// </summary>
    public bool IsKeyNull => (_headerState & NullKeyFlag) != 0;

    // Sign-extends the low 28 bits so the negative header sentinels survive packing.
    private int PooledHeaderCount => (_headerState << (32 - HeaderCountBits)) >> (32 - HeaderCountBits);

    private static int PackHeaderState(int pooledHeaderCount, TimestampType timestampType, int flags)
    {
        System.Diagnostics.Debug.Assert(pooledHeaderCount is >= CallerOwnedHeaders and <= MaxPooledHeaderCount);
        System.Diagnostics.Debug.Assert((flags & ~FlagsMask) == 0);
        return (pooledHeaderCount & HeaderCountMask) | flags | ((int)timestampType << TimestampTypeShift);
    }

    /// <summary>
    /// Gets the topic-partition-offset.
    /// </summary>
    public TopicPartitionOffset TopicPartitionOffset => new(Topic, Partition, Offset, LeaderEpoch ?? -1);

}

// Keep the nullable epoch and 24-bit processing index in eight bytes without
// overlapping fields or depending on Nullable<int> padding and byte order.
internal readonly struct PackedProcessingEpoch
{
    private readonly uint _indexAndPresence;
    private readonly int _epochValue;

    private PackedProcessingEpoch(int epochValue, uint indexAndPresence)
    {
        _epochValue = epochValue;
        _indexAndPresence = indexAndPresence;
    }

    internal const int IndexCapacity = 1 << 24;
    // The low byte stores presence directly; the upper 24 bits hold the index.
    // Ordinary consumption initializes presence without shifting it to the high bit.
    private const uint HasEpoch = 1;

    internal static PackedProcessingEpoch FromEpoch(int? epoch)
    {
        return new(epoch.GetValueOrDefault(), epoch.HasValue ? HasEpoch : 0);
    }

    internal int? LeaderEpoch => (_indexAndPresence & HasEpoch) != 0 ? _epochValue : null;
    internal int Index => (int)(_indexAndPresence >> 8);
    internal PackedProcessingEpoch WithIndex(int index)
    {
        return new(_epochValue, (_indexAndPresence & HasEpoch) | ((uint)index << 8));
    }
}

/// <summary>
/// Type of timestamp on a message.
/// </summary>
public enum TimestampType
{
    /// <summary>
    /// Timestamp not available.
    /// </summary>
    NotAvailable = -1,

    /// <summary>
    /// Timestamp set by the producer.
    /// </summary>
    CreateTime = 0,

    /// <summary>
    /// Timestamp set by the broker when appending to the log.
    /// </summary>
    LogAppendTime = 1
}
#endif
