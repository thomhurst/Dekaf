namespace Dekaf.Outbox;

/// <summary>
/// Configuration for the outbox relay.
/// </summary>
public sealed class OutboxRelayOptions
{
    /// <summary>
    /// Default ordering bucket count.
    /// </summary>
    public const int DefaultBucketCount = 8;

    /// <summary>
    /// Default header name carrying the outbox message id for consumer-side deduplication.
    /// </summary>
    public const string DefaultMessageIdHeaderName = "x-outbox-message-id";

    /// <summary>
    /// Maximum <see cref="RelayId"/> length. Part of the store contract: stores persist the
    /// relay id in lease and heartbeat records and may size columns to exactly this bound,
    /// so a longer id must fail here at startup rather than on every store write.
    /// </summary>
    public const int MaxRelayIdLength = 128;

    /// <summary>
    /// Number of ordering buckets. Must match the <c>bucketCount</c> used when enqueuing
    /// messages, and must be identical across every relay instance sharing the outbox table.
    /// Changing it requires draining the table first: rows in buckets at or beyond the new
    /// count are never claimed.
    /// </summary>
    public int BucketCount
    {
        get; init;
    } = DefaultBucketCount;

    /// <summary>
    /// Maximum rows fetched and published per bucket per round trip.
    /// </summary>
    public int BatchSize
    {
        get; init;
    } = 500;

    /// <summary>
    /// Fallback delay before polling again when no bucket had work. A local commit
    /// notification interrupts this delay; writers without notifications rely on polling.
    /// </summary>
    public TimeSpan PollInterval
    {
        get; init;
    } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Delay before retrying after a store or publish failure. While cycles keep failing
    /// without publishing anything, the ceiling doubles per failure up to
    /// <see cref="LeaseRenewInterval"/>, and the relay waits a random time between this value
    /// and that ceiling, so relays sharing a failing store do not retry in step. A row Kafka
    /// rejects backs off only its own bucket, by the same growing delay while that row keeps
    /// failing; the relay's other buckets keep draining meanwhile, and a commit to one of them
    /// still ends the relay's wait. At most 4,294,967,294 milliseconds (about 49.7 days).
    /// </summary>
    public TimeSpan ErrorBackoff
    {
        get; init;
    } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a bucket lease remains valid without renewal. A relay that stalls longer
    /// than this loses its buckets to peers; rows it had published but not yet marked may
    /// then be republished (at-least-once duplicates, never loss).
    /// </summary>
    public TimeSpan LeaseDuration
    {
        get; init;
    } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often leases are renewed. Must be comfortably below <see cref="LeaseDuration"/>.
    /// Stores implementing IOutboxLeaseRenewalStore also renew while publication is pending.
    /// At most 4,294,967,294 milliseconds (about 49.7 days).
    /// </summary>
    public TimeSpan LeaseRenewInterval
    {
        get; init;
    } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Conservative bound for an entire PublishAsync call, including submission of every
    /// row, backpressure and all delivery attempts. Required when the store does not implement
    /// <see cref="IOutboxLeaseRenewalStore"/>. A single record's delivery timeout is not this bound.
    /// </summary>
    /// <remarks>
    /// This is a publisher timing contract, not a cancellation timeout. The relay reserves
    /// this much remaining lease time plus a renewal interval after fetching and stops if
    /// the publisher exceeds it.
    /// Cancellation cannot fence records already appended to Kafka. Null uses in-flight
    /// renewal and requires a store supporting that capability.
    /// </remarks>
    public TimeSpan? MaxPublishDuration
    {
        get; init;
    }

    /// <summary>
    /// Header name stamped with <see cref="OutboxMessage.MessageId"/> on every published
    /// record, enabling consumer-side deduplication.
    /// </summary>
    public string MessageIdHeaderName
    {
        get; init;
    } = DefaultMessageIdHeaderName;

    /// <summary>
    /// Unique identifier for this relay instance, at most <see cref="MaxRelayIdLength"/>
    /// characters. Defaults to machine name plus a random suffix, which is correct for
    /// almost all deployments.
    /// </summary>
    public string RelayId
    {
        get; init;
    } = $"{Environment.MachineName}-{Guid.NewGuid():N}";

    /// <summary>
    /// Stable logical outbox name used in metric tags. Use distinct names for independent
    /// stores in one process; never use message identifiers or generated relay identifiers.
    /// </summary>
    public string MetricsName
    {
        get; init;
    } = "outbox";

    /// <summary>Minimum delay between store metric queries, measured after each query completes. At most 4,294,967,294 milliseconds.</summary>
    public TimeSpan MetricsCollectionInterval
    {
        get; init;
    } = TimeSpan.FromSeconds(30);

    /// <summary>Cancellation timeout for each optional store metric query. At most 4,294,967,294 milliseconds.</summary>
    public TimeSpan MetricsCollectionTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Samples whole-store backlog metrics only while this relay owns bucket zero, so a store
    /// shared by many relays answers one aggregate query per interval instead of one per relay.
    /// Defaults to true. Non-owners report unavailable backlog metrics; aggregate the gauges
    /// across pods using maximum. A relay starts sampling as soon as it is handed bucket zero.
    /// Set to false to sample on every relay, for dashboards that read one pod; every relay
    /// sharing the store should use the same value.
    /// </summary>
    public bool CollectMetricsOnBucketZeroOwnerOnly
    {
        get; init;
    } = true;

    /// <summary>
    /// Validates option consistency. Called by the relay at startup.
    /// </summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(BucketCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ErrorBackoff, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseRenewInterval, TimeSpan.Zero);
        ArgumentException.ThrowIfNullOrEmpty(MessageIdHeaderName);
        ArgumentException.ThrowIfNullOrEmpty(RelayId);
        ArgumentException.ThrowIfNullOrWhiteSpace(MetricsName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MetricsName.Length, 64);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MetricsCollectionInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MetricsCollectionTimeout, TimeSpan.Zero);

        // The longest delay Task.Delay accepts. PollInterval needs no limit: the idle wait ends
        // at the next lease renewal at the latest.
        var maximumTimerDuration = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ErrorBackoff, maximumTimerDuration);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(LeaseRenewInterval, maximumTimerDuration);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MetricsCollectionInterval, maximumTimerDuration);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MetricsCollectionTimeout, maximumTimerDuration);

        if (RelayId.Length > MaxRelayIdLength)
        {
            throw new ArgumentException(
                $"RelayId must be at most {MaxRelayIdLength} characters; stores size their " +
                $"lease and heartbeat columns to that bound. Got {RelayId.Length}.");
        }

        if (LeaseRenewInterval >= LeaseDuration)
        {
            throw new ArgumentException(
                "LeaseRenewInterval must be less than LeaseDuration, otherwise leases expire between renewals.");
        }

        if (MaxPublishDuration is { } publishDuration)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(publishDuration, TimeSpan.Zero);
            if (publishDuration >= LeaseDuration - LeaseRenewInterval)
            {
                throw new ArgumentException(
                    "MaxPublishDuration plus LeaseRenewInterval must be less than LeaseDuration.");
            }
        }
    }
}
