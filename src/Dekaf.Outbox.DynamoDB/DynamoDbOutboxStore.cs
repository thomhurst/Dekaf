using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Outbox.DynamoDB;

/// <summary>
/// Amazon DynamoDB implementation of <see cref="IOutboxStore"/>.
/// </summary>
/// <remarks>
/// <para>All items live in one table under <see cref="DynamoDbOutboxOptions.KeyPrefix"/>; see
/// the package documentation for the item layout. Enqueue with
/// <see cref="IDynamoDbOutboxWriter"/>, which shares that layout.</para>
/// <para><b>Leases:</b> each lease is one conditional <c>UpdateItem</c>, the only atomic
/// primitive the contract needs. Every refused conditional write is billed, and the AWS SDK
/// reports it as an error, so acquisition first reads every lease and every heartbeat with
/// one strongly consistent query, plans the writes of every active relay from that read, and
/// carries out only its own. Relays that read the same state never write the same lease, so a
/// refusal means a real race during a membership change, not steady-state noise.</para>
/// <para><b>Clocks:</b> lease expiry and heartbeat age compare timestamps written by the
/// relay hosts, as <see cref="IOutboxStore.AcquireBucketLeasesAsync"/> describes.</para>
/// <para>This store runs on the relay's polling cadence, not on a Kafka hot path.</para>
/// </remarks>
public sealed partial class DynamoDbOutboxStore : IOutboxStore, IOutboxLeaseRenewalStore, IOutboxLeaseOwnershipStore,
    IOutboxMetricsStore, IOutboxBatchStore
{
    /// <summary>
    /// Dead heartbeats are pruned once per this many acquisition rounds of the lowest-ranked
    /// active relay; records older than this many lease durations are removed.
    /// </summary>
    private const int HeartbeatPruneFactor = 10;

    /// <summary>
    /// The other relays prune once per this many acquisition rounds, so the records still go
    /// when the lowest-ranked relay rarely runs a full round or its deletes keep failing,
    /// without every relay of a fleet deleting the same records at the same cadence: each
    /// delete costs a write on the coordination partition, even of a record already gone.
    /// </summary>
    private const int FollowerPruneFactor = HeartbeatPruneFactor * 10;

    private const int BatchWriteLimit = 25;
    private const int MaxBatchWriteAttempts = 8;

    /// <summary>
    /// How many times a release reads the leases before it gives up on undoing a write that a
    /// cancelled acquisition round landed after it. The first pass hands the leases back, the
    /// rest confirm; the bound keeps a stopping host from reading forever.
    /// </summary>
    private const int MaxReleaseAttempts = 3;

    /// <summary>
    /// Gaps probed per read. Many writers in flight leave many gaps in one batch; the bound
    /// keeps the probes a fraction of the fetch they guard. The rows behind the first gap
    /// left unprobed wait for the next fetch; they are never returned unchecked.
    /// </summary>
    private const int MaxGapProbes = 8;

    /// <summary>
    /// Rows the backlog sample reads with each bucket's head. A small backlog is counted by
    /// this one query; a larger one resumes counting after it, so no row is read twice.
    /// </summary>
    private const int PendingHeadPageLimit = 100;

    private readonly IAmazonDynamoDB _client;
    private readonly DynamoDbOutboxOptions _options;
    private readonly DynamoDbOutboxSchema _schema;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    // Last sequence number deleted per bucket. The relay serializes fetches and marks, so no lock.
    private readonly long[] _lastSequence;
    private int _acquisitionRound;
    // Latest timestamp any heartbeat of this store was sent with; see StoppedTimestamp.
    private long _lastHeartbeatSent;
    // The round that found the relay a distant standby; null otherwise. Only the relay's
    // acquisitions touch it, and the relay serializes those.
    private DistantStandby? _distantStandby;

    /// <param name="relayId">Named, so a store that serves a second relay id does not answer
    /// it from the first one's place in the queue.</param>
    /// <param name="since">When the round ran, in UTC ticks.</param>
    private sealed class DistantStandby(string relayId, long since)
    {
        public string RelayId
        {
            get;
        } = relayId;

        public long Since
        {
            get;
        } = since;

        /// <summary>The latest acquisition, answered or not, in UTC ticks.</summary>
        public long LastCall
        {
            get; set;
        } = since;
    }

    /// <summary>
    /// Creates the store. The caller owns <paramref name="client"/>.
    /// </summary>
    public DynamoDbOutboxStore(
        IAmazonDynamoDB client,
        DynamoDbOutboxOptions options,
        TimeProvider? timeProvider = null,
        ILogger<DynamoDbOutboxStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        _client = client;
        _options = options;
        _schema = new DynamoDbOutboxSchema(options);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<DynamoDbOutboxStore>.Instance;
        _lastSequence = new long[options.BucketCount];
    }

    // The hint orders blind probes. This store reads every lease before it writes, which
    // tells it more than the hint can, so both acquisitions are the same.
    ValueTask<IReadOnlyList<int>> IOutboxLeaseOwnershipStore.AcquireBucketLeasesAsync(
        OutboxLeaseRequest request,
        IReadOnlyList<int> previousBuckets,
        CancellationToken cancellationToken)
    {
        return AcquireBucketLeasesAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(
        OutboxLeaseRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfBucketCountDiffers(request);

        // One timestamp for the whole round: a heartbeat and the leases written with it then
        // lapse on the same tick, so a dead relay's share and buckets free up together.
        long now = _timeProvider.GetUtcNow().UtcTicks;
        if (IsRestingStandby(request, now))
        {
            return [];
        }

        // A round that fails proves nothing about the queue, so the next one runs in full.
        bool wasDistantStandby = _distantStandby?.RelayId == request.RelayId;
        _distantStandby = null;
        long expiry = now + request.LeaseDuration.Ticks;

        // Before the read, so peers see this relay as early as possible.
        bool heartbeatRecorded = await RecordHeartbeatAsync(request.RelayId, now, cancellationToken)
            .ConfigureAwait(false);

        Coordination coordination = await ReadCoordinationAsync(request, now, cancellationToken).ConfigureAwait(false);
        DynamoDbLeasePlan plan = DynamoDbLeasePlanner.Plan(
            request.BucketCount, coordination.ActiveRelayIds, request.RelayId, coordination.Leases);

        var owned = new List<int>(plan.Keep.Count + plan.Claim.Count);
        var write = new LeaseWrite(request.RelayId, now, expiry);

        long SeenExpiry(int bucket)
        {
            return coordination.SeenExpiry[bucket];
        }

        // Renew first: these leases are the ones being published and the closest to expiry.
        IReadOnlyList<int> keep = LeasesThatMoveForward(plan.Keep, coordination.SeenExpiry, expiry, request.RelayId);
        bool[] kept = await WriteLeasesAsync(keep, KeepLeaseRequest, SeenExpiry, write, cancellationToken)
            .ConfigureAwait(false);
        Collect(keep, kept, owned, request.RelayId, claimed: false);

        await WriteLeasesAsync(plan.Release, ReleaseLeaseRequest, SeenExpiry, write, cancellationToken)
            .ConfigureAwait(false);

        // A refused heartbeat means this host's clock is behind a timestamp already written for
        // its relay id, so the expiry of this round is too early. A kept lease is guarded by the expiry it
        // already stores (see LeasesThatMoveForward); a claim has none to compare with, and a
        // peer could take the bucket the moment it lapses on the peer's clock, while this relay
        // still counts a whole lease duration. Claim nothing until the clock has caught up.
        if (heartbeatRecorded)
        {
            bool[] claimed = await WriteLeasesAsync(plan.Claim, ClaimLeaseRequest, SeenExpiry, write, cancellationToken)
                .ConfigureAwait(false);
            Collect(plan.Claim, claimed, owned, request.RelayId, claimed: true);
        }
        else if (plan.Claim.Count > 0)
        {
            LogClaimsSkipped(request.RelayId, plan.Claim.Count);
        }

        // Pruning is housekeeping, not correctness; run it occasionally instead of per round.
        // Every relay reads the same stale records, so only the lowest-ranked active relay
        // prunes at the normal cadence (the planner sorted the active relays and added this
        // one), and the others at a slower one, in case it does not.
        bool lowestRanked = coordination.ActiveRelayIds[0] == request.RelayId;
        if (++_acquisitionRound % (lowestRanked ? HeartbeatPruneFactor : FollowerPruneFactor) == 0
            && coordination.StaleRelayIds.Count > 0)
        {
            await PruneHeartbeatsAsync(coordination.StaleRelayIds, now, request, cancellationToken).ConfigureAwait(false);
        }

        // Not after a refused heartbeat: peers may not count this relay at all, so what it
        // read about its place in the queue is not what they plan with.
        if (heartbeatRecorded && plan.StandbyRank >= request.BucketCount)
        {
            _distantStandby = new DistantStandby(request.RelayId, now);
            if (!wasDistantStandby)
            {
                LogDistantStandby(request.RelayId, plan.StandbyRank);
            }
        }

        owned.Sort();
        return owned;
    }

    /// <summary>
    /// Whether this acquisition can be answered without a request. With more relays than
    /// buckets most relays own nothing, and each of their rounds costs a heartbeat write and a
    /// coordination read that change nothing. The standbys next in line keep the relay's
    /// cadence, one per bucket, so that they take over what frees up as promptly as before,
    /// even if every owner stops at once. A relay behind them is only there to be counted:
    /// it refreshes its heartbeat often enough to stay active, and finds out that it has moved
    /// up when it does.
    /// </summary>
    private bool IsRestingStandby(OutboxLeaseRequest request, long now)
    {
        if (_distantStandby is not { } standby || standby.RelayId != request.RelayId)
        {
            return false;
        }

        long rested = now - standby.Since;
        long sinceLastCall = now - standby.LastCall;
        standby.LastCall = now;

        // The relay calls at its own cadence, which the store is not told, so the time since
        // the last call stands in for the time until the next one. The heartbeat is refreshed
        // by the last call that comes within three quarters of the lease duration for which
        // peers count it: every other round with the default timings, and every round with a
        // renew interval too long to skip one. A clock that was set back says nothing about
        // the age of the heartbeat.
        return rested >= 0 && sinceLastCall >= 0
            && rested + sinceLastCall < request.LeaseDuration.Ticks / 4 * 3;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RenewBucketLeasesAsync(
        OutboxLeaseRequest request,
        IReadOnlyList<int> buckets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(buckets);
        if (buckets.Count == 0)
        {
            return true;
        }

        for (int index = 0; index < buckets.Count; index++)
        {
            if ((uint)buckets[index] >= (uint)request.BucketCount)
            {
                return false;
            }
        }

        long now = _timeProvider.GetUtcNow().UtcTicks;
        long expiry = now + request.LeaseDuration.Ticks;
        bool[] renewed = await WriteLeasesAsync(
            buckets, RenewLeaseRequest, static _ => 0, new LeaseWrite(request.RelayId, now, expiry), cancellationToken)
            .ConfigureAwait(false);

        // Matching leases may already be extended after a partial mismatch. The relay drops
        // its local ownership and reacquires valid buckets on the next cycle, rather than
        // continuing publication on a partially renewed set.
        if (Array.IndexOf(renewed, false) >= 0)
        {
            return false;
        }

        await RecordHeartbeatAsync(request.RelayId, now, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask ReleaseBucketLeasesAsync(
        OutboxLeaseRequest request,
        IReadOnlyList<int> previousBuckets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // A stop cancels the acquisition round it interrupts, but a request the client gave up
        // on can still reach DynamoDB afterwards. A claim that lands then names a relay that
        // is gone as the owner of a bucket, and its peers wait a whole lease duration for a
        // handover that already happened. No condition can refuse it, because the lease it
        // claims is one this release never writes, so the release reads again instead and
        // hands back whatever a straggler took, until a read comes back clean.
        for (int attempt = 0; attempt < MaxReleaseAttempts; attempt++)
        {
            long now = _timeProvider.GetUtcNow().UtcTicks;

            // Peers stop dividing the buckets by a relay count that still includes this one.
            // The record is stamped rather than deleted, because a heartbeat only moves its
            // timestamp forward and a deleted record leaves nothing to refuse the heartbeat of
            // the cancelled round. Written even when the relay has no record yet, so a first
            // heartbeat still on its way is refused too.
            // Before the leases, not after: a release that a throttled write or the shutdown
            // deadline cuts short then leaves leases that expire, which costs what no release
            // costs. The other order leaves freed buckets next to a live heartbeat, and peers
            // keep those reserved for a relay that is gone until the heartbeat ages out.
            if (attempt == 0)
            {
                await WriteRelayRecordAsync(request.RelayId, StoppedTimestamp(now), stopped: true, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Released by owner, not by previousBuckets: the read also finds leases that an
            // acquisition claimed before it failed, and stale lease items beyond the bucket count.
            var owned = new List<int>();
            var seenExpiry = new Dictionary<int, long>();
            await foreach (Dictionary<string, AttributeValue> item in QueryCoordinationAsync(DynamoDbOutboxSchema.LeaseSortKeyPrefix, cancellationToken)
                .ConfigureAwait(false))
            {
                if (TryReadLease(item, out int bucket, out string? owner, out long expiresAt) && owner == request.RelayId)
                {
                    owned.Add(bucket);
                    seenExpiry[bucket] = expiresAt;
                }
            }

            if (attempt > 0 && owned.Count == 0)
            {
                return;
            }

            // The owner guard leaves a lease alone that a peer took over after it expired.
            await WriteLeasesAsync(
                owned, ReleaseLeaseRequest, bucket => seenExpiry[bucket], new LeaseWrite(request.RelayId, now, now),
                cancellationToken).ConfigureAwait(false);
        }

        // Only reached while a straggler keeps taking buckets back. Whatever it holds now is
        // handed over when the lease expires, as it is for a relay that never released.
        LogReleaseUnfinished(request.RelayId, request.LeaseDuration);
    }

    /// <summary>
    /// Probes each bucket with an eventually consistent one-item query. A stale answer costs
    /// one empty fetch or one poll interval; it halves the read cost of an idle relay.
    /// </summary>
    public async ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(
        IReadOnlyList<int> buckets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        if (buckets.Count == 0)
        {
            return [];
        }

        bool[] hasPending = new bool[buckets.Count];
        await BoundedConcurrency.ForAsync(buckets.Count, _options.MaxConcurrency, async (index, token) =>
        {
            QueryResponse response = await _client.QueryAsync(HeadQuery(buckets[index], _schema.SortKeyName), token)
                .ConfigureAwait(false);
            hasPending[index] = response.Items is { Count: > 0 };
        }, cancellationToken).ConfigureAwait(false);

        var pending = new List<int>();
        for (int index = 0; index < buckets.Count; index++)
        {
            if (hasPending[index])
            {
                pending.Add(buckets[index]);
            }
        }

        pending.Sort();
        return pending;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(
        int bucket,
        int maxCount,
        CancellationToken cancellationToken = default)
    {
        OutboxBatch batch = await GetNextBatchWithContinuationAsync(bucket, maxCount, cancellationToken).ConfigureAwait(false);
        return batch.Messages;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads one DynamoDB query page (at most 1 MB) per call, so a bucket of large rows is
    /// published a page at a time instead of buffered in full before its first publish. The
    /// batch reports <see cref="OutboxBatch.HasMore"/> when the page ended before the bucket
    /// did, or when the ordering check cut it short.
    /// </remarks>
    public async ValueTask<OutboxBatch> GetNextBatchWithContinuationAsync(
        int bucket,
        int maxCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bucket);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        (List<OutboxMessage> messages, bool hasMore) = await QueryBatchAsync(bucket, maxCount, cancellationToken).ConfigureAwait(false);
        (int inOrder, bool lateArrival) = await CountInOrderAsync(bucket, messages, cancellationToken).ConfigureAwait(false);
        if (lateArrival)
        {
            // Read once more: the read that follows a committed write sees all of it. Another
            // transaction can commit into a gap during that read too, so it is checked the
            // same way, and a second late arrival cuts the batch short instead of a third read.
            (messages, hasMore) = await QueryBatchAsync(bucket, maxCount, cancellationToken).ConfigureAwait(false);
            (inOrder, _) = await CountInOrderAsync(bucket, messages, cancellationToken).ConfigureAwait(false);
        }

        // Only the rows in front of the first gap that is unprobed or holds a late arrival.
        // The next fetch probes that gap again, from the baseline the marked prefix leaves.
        // The rows cut off are still pending, so the relay reads again without waiting.
        if (inOrder < messages.Count)
        {
            messages.RemoveRange(inOrder, messages.Count - inOrder);
            hasMore = true;
        }

        return new OutboxBatch(messages, hasMore);
    }

    /// <summary>
    /// Reads one query page. DynamoDB ends a page at <paramref name="maxCount"/> items or 1 MB,
    /// whichever comes first, and returns a continuation key in either case; the next fetch
    /// starts from the bucket head again, after the relay has marked this page.
    /// </summary>
    private async Task<(List<OutboxMessage> Messages, bool HasMore)> QueryBatchAsync(
        int bucket, int maxCount, CancellationToken cancellationToken)
    {
        // Strongly consistent: an eventually consistent read could return rows that
        // MarkPublishedAsync already deleted, and the relay would publish them again.
        QueryResponse response = await _client.QueryAsync(new QueryRequest
        {
            TableName = _schema.TableName,
            KeyConditionExpression = "#pk = :pk",
            ExpressionAttributeNames = new Dictionary<string, string> { ["#pk"] = _schema.PartitionKeyName },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":pk"] = new() { S = _schema.MessagePartition(bucket) }
            },
            ConsistentRead = true,
            ScanIndexForward = true,
            Limit = maxCount
        }, cancellationToken).ConfigureAwait(false);

        List<Dictionary<string, AttributeValue>>? items = response.Items;
        var messages = new List<OutboxMessage>(items?.Count ?? 0);
        if (items is not null)
        {
            foreach (Dictionary<string, AttributeValue> item in items)
            {
                ThrowIfWriterBucketCountDiffers(bucket, item);
                messages.Add(_schema.FromItem(bucket, item));
            }
        }

        return (messages, response.LastEvaluatedKey is { Count: > 0 });
    }

    /// <summary>
    /// Counts the leading <paramref name="messages"/> that no message committed in front of
    /// while the query was running, and reports whether a probe found such a message.
    /// </summary>
    /// <remarks>
    /// A query is only read-committed against <c>TransactWriteItems</c>: it can pass the
    /// position of message n before a transaction commits and still return n+1 of the same
    /// transaction. Publishing that batch would put n+1 ahead of n. A gap is normal (an
    /// abandoned reservation, a writer that has reserved but not committed), so each gap gets
    /// one cheap range probe, and only a probe that finds a message costs a second fetch.
    /// A writer that has reserved but not committed is outside this: its message does not
    /// exist yet, and writers that do not serialize their commits have no order to keep.
    /// The count stops at a gap the probe budget does not reach: an unprobed gap proves
    /// nothing about the rows behind it. The probes run concurrently, so a batch with many
    /// gaps costs one round trip of probes rather than one per gap.
    /// </remarks>
    private async Task<(int InOrder, bool LateArrival)> CountInOrderAsync(
        int bucket, List<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        // The baseline is the last message this store deleted, not the last it returned: a
        // batch that was returned but not marked is read again, and a transaction can commit
        // into one of its gaps during that second read just as it can during the first.
        // The baseline is known only while this store keeps publishing the bucket. After a
        // start or a handover it is not, and everything below the head is the gap: one probe
        // per fetch until the first batch is marked. A stale value from an earlier ownership
        // is merely a wider gap.
        long expected = bucket < _lastSequence.Length && _lastSequence[bucket] > 0 ? _lastSequence[bucket] + 1 : 1;
        GapProbe[]? probes = null;
        int probeCount = 0;
        int inOrder = messages.Count;
        for (int index = 0; index < messages.Count; index++)
        {
            OutboxMessage message = messages[index];
            if (message.Id > expected)
            {
                // The first gap is always within budget, so a batch keeps at least one row
                // unless a probe finds a late arrival in front of all of them.
                if (probeCount == MaxGapProbes)
                {
                    inOrder = index;
                    break;
                }

                probes ??= new GapProbe[MaxGapProbes];
                probes[probeCount++] = new GapProbe(index, expected, message.Id - 1);
            }

            expected = Math.Max(expected, message.Id + 1);
        }

        if (probeCount == 0)
        {
            return (inOrder, false);
        }

        GapProbe[] gaps = probes!;
        bool[] found = new bool[probeCount];
        await BoundedConcurrency.ForAsync(probeCount, _options.MaxConcurrency, async (probe, token) =>
        {
            GapProbe gap = gaps[probe];
            found[probe] = await ExistsBetweenAsync(bucket, gap.First, gap.Last, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        // The earliest gap that holds a late arrival cuts the batch in front of it.
        for (int probe = 0; probe < probeCount; probe++)
        {
            if (found[probe])
            {
                return (gaps[probe].Index, true);
            }
        }

        return (inOrder, false);
    }

    private readonly record struct GapProbe(int Index, long First, long Last);

    private async Task<bool> ExistsBetweenAsync(int bucket, long first, long last, CancellationToken cancellationToken)
    {
        QueryResponse response = await _client.QueryAsync(new QueryRequest
        {
            TableName = _schema.TableName,
            KeyConditionExpression = "#pk = :pk AND #sk BETWEEN :first AND :last",
            ExpressionAttributeNames = new Dictionary<string, string>
            {
                ["#pk"] = _schema.PartitionKeyName,
                ["#sk"] = _schema.SortKeyName
            },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":pk"] = new() { S = _schema.MessagePartition(bucket) },
                [":first"] = new() { S = DynamoDbOutboxSchema.MessageSortKey(first) },
                [":last"] = new() { S = DynamoDbOutboxSchema.MessageSortKey(last) }
            },
            ConsistentRead = true,
            Select = Select.COUNT,
            Limit = 1
        }, cancellationToken).ConfigureAwait(false);
        return response.Count > 0;
    }

    /// <inheritdoc />
    public async ValueTask MarkPublishedAsync(
        int bucket,
        IReadOnlyList<OutboxMessage> publishedMessages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publishedMessages);

        // In ascending chunks, one after another: if a chunk fails, the rows that remain are
        // a suffix, so the retry republishes them in order.
        for (int offset = 0; offset < publishedMessages.Count; offset += BatchWriteLimit)
        {
            int count = Math.Min(BatchWriteLimit, publishedMessages.Count - offset);
            var deletes = new List<WriteRequest>(count);
            for (int index = offset; index < offset + count; index++)
            {
                deletes.Add(new WriteRequest
                {
                    DeleteRequest = new DeleteRequest { Key = _schema.MessageKey(bucket, publishedMessages[index].Id) }
                });
            }

            await DeleteBatchAsync(deletes, cancellationToken).ConfigureAwait(false);

            // Per chunk: what a failed later chunk leaves behind is read again from here.
            if ((uint)bucket < (uint)_lastSequence.Length)
            {
                _lastSequence[bucket] = Math.Max(_lastSequence[bucket], publishedMessages[offset + count - 1].Id);
            }
        }
    }

    /// <summary>
    /// Counts each bucket up to <see cref="DynamoDbOutboxOptions.PendingCountLimit"/> and
    /// reports the earliest creation time among the bucket heads. DynamoDB has no aggregate:
    /// the head of a bucket is its oldest enqueue, which is the row a stalled outbox is stuck on.
    /// </summary>
    public async ValueTask<OutboxPendingMetrics?> GetPendingMetricsAsync(CancellationToken cancellationToken = default)
    {
        long[] counts = new long[_options.BucketCount];
        long[] oldest = new long[_options.BucketCount];
        await BoundedConcurrency.ForAsync(_options.BucketCount, _options.MaxConcurrency, async (bucket, token) =>
        {
            // One query reads the head and counts the first page: only the timestamps travel,
            // and DynamoDB bills the page the same as a count of it.
            QueryRequest request = HeadQuery(bucket, DynamoDbOutboxSchema.CreatedAtUtc);
            request.Limit = Math.Min(PendingHeadPageLimit, _options.PendingCountLimit);
            QueryResponse head = await _client.QueryAsync(request, token).ConfigureAwait(false);
            if (head.Items is not { Count: > 0 } items)
            {
                return;
            }

            if (DynamoDbOutboxSchema.TryReadNumber(items[0], DynamoDbOutboxSchema.CreatedAtUtc, out long createdAt))
            {
                oldest[bucket] = createdAt;
            }

            long count = items.Count;
            if (head.LastEvaluatedKey is { Count: > 0 } next && count < _options.PendingCountLimit)
            {
                count = await CountBucketAsync(bucket, next, count, token).ConfigureAwait(false);
            }

            counts[bucket] = count;
        }, cancellationToken).ConfigureAwait(false);

        long pendingCount = 0;
        long oldestTicks = 0;
        for (int bucket = 0; bucket < counts.Length; bucket++)
        {
            pendingCount += counts[bucket];
            if (oldest[bucket] != 0 && (oldestTicks == 0 || oldest[bucket] < oldestTicks))
            {
                oldestTicks = oldest[bucket];
            }
        }

        return new OutboxPendingMetrics(
            pendingCount, oldestTicks == 0 ? null : new DateTimeOffset(oldestTicks, TimeSpan.Zero));
    }

    private async Task<long> CountBucketAsync(
        int bucket, Dictionary<string, AttributeValue> startAfter, long counted, CancellationToken cancellationToken)
    {
        long count = counted;
        Dictionary<string, AttributeValue>? startKey = startAfter;
        do
        {
            QueryResponse response = await _client.QueryAsync(new QueryRequest
            {
                TableName = _schema.TableName,
                KeyConditionExpression = "#pk = :pk",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#pk"] = _schema.PartitionKeyName },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":pk"] = new() { S = _schema.MessagePartition(bucket) }
                },
                Select = Select.COUNT,
                Limit = (int)(_options.PendingCountLimit - count),
                ExclusiveStartKey = startKey
            }, cancellationToken).ConfigureAwait(false);

            count += response.Count ?? 0;
            startKey = response.LastEvaluatedKey is { Count: > 0 } lastKey ? lastKey : null;
        }
        while (startKey is not null && count < _options.PendingCountLimit);

        return count;
    }

    private QueryRequest HeadQuery(int bucket, string projectedAttribute)
    {
        return new()
        {
            TableName = _schema.TableName,
            KeyConditionExpression = "#pk = :pk",
            ProjectionExpression = "#projected",
            ExpressionAttributeNames = new Dictionary<string, string>
            {
                ["#pk"] = _schema.PartitionKeyName,
                ["#projected"] = projectedAttribute
            },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":pk"] = new() { S = _schema.MessagePartition(bucket) }
            },
            ScanIndexForward = true,
            Limit = 1
        };
    }

    private async Task DeleteBatchAsync(List<WriteRequest> deletes, CancellationToken cancellationToken)
    {
        List<WriteRequest> pending = deletes;
        for (int attempt = 1; ; attempt++)
        {
            BatchWriteItemResponse response = await _client.BatchWriteItemAsync(new BatchWriteItemRequest
            {
                RequestItems = new Dictionary<string, List<WriteRequest>> { [_schema.TableName] = pending }
            }, cancellationToken).ConfigureAwait(false);

            // DynamoDB returns what it throttled instead of failing the request.
            if (response.UnprocessedItems is null
                || !response.UnprocessedItems.TryGetValue(_schema.TableName, out List<WriteRequest>? unprocessed)
                || unprocessed.Count == 0)
            {
                return;
            }

            if (attempt == MaxBatchWriteAttempts)
            {
                // The rows stay pending and are published again: duplicates, never loss.
                throw new InvalidOperationException(
                    $"DynamoDB left {unprocessed.Count} published outbox message(s) undeleted after " +
                    $"{MaxBatchWriteAttempts} attempts. The table is throttling writes.");
            }

            pending = unprocessed;
            int ceiling = Math.Min(1000, 25 << attempt);
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(ceiling / 2, ceiling + 1)), _timeProvider,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void ThrowIfBucketCountDiffers(OutboxLeaseRequest request)
    {
        if (request.BucketCount != _options.BucketCount)
        {
            throw new OutboxMisconfigurationException(
                $"OutboxRelayOptions.BucketCount is {request.BucketCount} but DynamoDbOutboxOptions.BucketCount is " +
                $"{_options.BucketCount}. The writer stamps and validates messages with the latter, so the two must match.");
        }
    }

    /// <summary>
    /// A writer with another bucket count hashes the same key to another bucket, so that
    /// key's messages lose their order, and a writer with a larger count also fills buckets
    /// no relay claims. DynamoDB cannot list those partitions cheaply, but such a writer
    /// spreads its messages over the claimed buckets too, where the stamp gives it away.
    /// </summary>
    private void ThrowIfWriterBucketCountDiffers(int bucket, Dictionary<string, AttributeValue> item)
    {
        if (DynamoDbOutboxSchema.TryReadNumber(item, DynamoDbOutboxSchema.BucketCount, out long writerBucketCount)
            && writerBucketCount != _options.BucketCount)
        {
            throw new OutboxMisconfigurationException(
                $"Outbox bucket {bucket} holds a message enqueued with a bucket count of {writerBucketCount}, but this " +
                $"relay uses {_options.BucketCount}. Messages of one key would be published from different buckets, " +
                "and buckets beyond the relay's count would never be published. Align the bucket count across all " +
                "writers and relays, and drain the table before changing it.");
        }
    }
}
