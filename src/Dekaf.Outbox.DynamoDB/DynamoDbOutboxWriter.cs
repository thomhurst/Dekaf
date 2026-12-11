using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Dekaf.Outbox.DynamoDB;

/// <summary>
/// Default <see cref="IDynamoDbOutboxWriter"/>.
/// </summary>
public sealed class DynamoDbOutboxWriter : IDynamoDbOutboxWriter
{
    /// <summary>
    /// The DynamoDB limit on the actions of one <c>TransactWriteItems</c> request.
    /// </summary>
    public const int MaxTransactionItems = 100;

    private readonly IAmazonDynamoDB _client;
    private readonly DynamoDbOutboxOptions _options;
    private readonly DynamoDbOutboxSchema _schema;
    private readonly IOutboxNotifier? _notifier;
    private readonly SequenceLane[] _lanes;

    /// <summary>
    /// Creates the writer. The caller owns <paramref name="client"/>.
    /// </summary>
    /// <param name="notifier">The local relay's notifier, or null in a process without a relay.</param>
    public DynamoDbOutboxWriter(
        IAmazonDynamoDB client,
        DynamoDbOutboxOptions options,
        IOutboxNotifier? notifier = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        _client = client;
        _options = options;
        _schema = new DynamoDbOutboxSchema(options);
        _notifier = notifier;
        _lanes = new SequenceLane[options.BucketCount];
        for (int bucket = 0; bucket < _lanes.Length; bucket++)
        {
            _lanes[bucket] = new SequenceLane(bucket);
        }
    }

    /// <inheritdoc />
    public async ValueTask<TransactWriteItem> CreateTransactWriteItemAsync(
        OutboxMessage message,
        CancellationToken cancellationToken = default)
    {
        ValidateMessage(message);
        long last = await ReserveSequencesAsync(message.Bucket, 1, cancellationToken).ConfigureAwait(false);
        return CreatePut(message, last);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TransactWriteItem>> CreateTransactWriteItemsAsync(
        IReadOnlyList<OutboxMessage> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return [];
        }

        var perBucket = new Dictionary<int, int>();
        for (int index = 0; index < messages.Count; index++)
        {
            ValidateMessage(messages[index]);
            perBucket[messages[index].Bucket] = perBucket.GetValueOrDefault(messages[index].Bucket) + 1;
        }

        // One atomic reservation per bucket covers all of that bucket's messages.
        int[] buckets = new int[perBucket.Count];
        perBucket.Keys.CopyTo(buckets, 0);
        long[] next = new long[buckets.Length];
        await BoundedConcurrency.ForAsync(buckets.Length, _options.MaxConcurrency, async (index, token) =>
        {
            int count = perBucket[buckets[index]];
            next[index] = await ReserveSequencesAsync(buckets[index], count, token).ConfigureAwait(false) - count + 1;
        }, cancellationToken).ConfigureAwait(false);

        var items = new TransactWriteItem[messages.Count];
        for (int index = 0; index < messages.Count; index++)
        {
            int slot = Array.IndexOf(buckets, messages[index].Bucket);
            items[index] = CreatePut(messages[index], next[slot]++);
        }

        return items;
    }

    /// <inheritdoc />
    public void NotifyCommitted(OutboxMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (_notifier is IOutboxBucketNotifier bucketNotifier)
        {
            bucketNotifier.NotifyCommitted(message.Bucket);
        }
        else
        {
            _notifier?.NotifyCommitted();
        }
    }

    /// <inheritdoc />
    public void NotifyCommitted(IReadOnlyList<OutboxMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0 || _notifier is null)
        {
            return;
        }

        if (_notifier is not IOutboxBucketNotifier bucketNotifier)
        {
            _notifier.NotifyCommitted();
            return;
        }

        if (messages.Count == 1)
        {
            bucketNotifier.NotifyCommitted(messages[0].Bucket);
            return;
        }

        // A HashSet keeps the exact bucket ids on the cross-process notification transport.
        var buckets = new HashSet<int>();
        for (int index = 0; index < messages.Count; index++)
        {
            buckets.Add(messages[index].Bucket);
        }

        bucketNotifier.NotifyCommitted(buckets);
    }

    /// <inheritdoc />
    public async ValueTask EnqueueAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        TransactWriteItem item = await CreateTransactWriteItemAsync(message, cancellationToken).ConfigureAwait(false);
        try
        {
            await _client.PutItemAsync(new PutItemRequest
            {
                TableName = item.Put.TableName,
                Item = item.Put.Item,
                ConditionExpression = item.Put.ConditionExpression,
                ExpressionAttributeNames = item.Put.ExpressionAttributeNames,
                ReturnValuesOnConditionCheckFailure = item.Put.ReturnValuesOnConditionCheckFailure
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException refused) when (IsSameMessage(refused.Item, message))
        {
            // The AWS SDK retried a put whose first attempt was applied but whose response
            // was lost. The message is stored, so this is a success, not an overwrite.
        }

        NotifyCommitted(message);
    }

    /// <inheritdoc />
    public async ValueTask EnqueueAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return;
        }

        // One conditional put is as atomic as a one-item transaction at half the write units.
        if (messages.Count == 1)
        {
            await EnqueueAsync(messages[0], cancellationToken).ConfigureAwait(false);
            return;
        }

        if (messages.Count > MaxTransactionItems)
        {
            throw new ArgumentException(
                $"DynamoDB commits at most {MaxTransactionItems} items atomically; got {messages.Count} messages.",
                nameof(messages));
        }

        IReadOnlyList<TransactWriteItem> items = await CreateTransactWriteItemsAsync(messages, cancellationToken).ConfigureAwait(false);
        try
        {
            await _client.TransactWriteItemsAsync(new TransactWriteItemsRequest
            {
                TransactItems = [.. items],
                // Set here rather than left to the AWS SDK to fill in: with one token for every
                // attempt, DynamoDB answers a retry of a transaction it already applied with
                // success instead of running the conditions again.
                ClientRequestToken = Guid.NewGuid().ToString("N")
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (TransactionCanceledException canceled) when (AreSameMessages(canceled.CancellationReasons, messages))
        {
            // The same request sent again after DynamoDB stopped recognising its token: every
            // put was refused by the very item an earlier attempt wrote. The messages are stored.
        }

        NotifyCommitted(messages);
    }

    // A transaction is all or nothing, so an applied one leaves every put refused by its own
    // item. Anything else (another reason, another message in the slot) is a real failure.
    private static bool AreSameMessages(List<CancellationReason>? reasons, IReadOnlyList<OutboxMessage> messages)
    {
        if (reasons is null || reasons.Count != messages.Count)
        {
            return false;
        }

        for (int index = 0; index < messages.Count; index++)
        {
            if (reasons[index].Code != "ConditionalCheckFailed" || !IsSameMessage(reasons[index].Item, messages[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSameMessage(Dictionary<string, AttributeValue>? stored, OutboxMessage message)
    {
        return stored is not null
        && stored.TryGetValue(DynamoDbOutboxSchema.MessageId, out AttributeValue? messageId)
        && Guid.TryParse(messageId.S, out Guid storedId)
        && storedId == message.MessageId;
    }

    private void ValidateMessage(OutboxMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if ((uint)message.Bucket >= (uint)_options.BucketCount)
        {
            throw new ArgumentException(
                $"The message is in bucket {message.Bucket}, outside [0, {_options.BucketCount}). Create messages " +
                "with the bucket count of DynamoDbOutboxOptions.BucketCount.", nameof(message));
        }
    }

    /// <summary>
    /// Reserves <paramref name="count"/> numbers on the bucket's counter. While a counter update
    /// for the bucket is in flight, later callers queue and share the next update: one
    /// <c>ADD</c> of their total, split into contiguous slices in queue order. Callers that wait
    /// together have neither committed nor seen each other's numbers, so sharing an update
    /// orders them exactly as concurrent updates would, and a caller that starts after another
    /// returned always gets a later update and higher numbers. Nothing is reserved ahead of a
    /// caller, so several writer instances still interleave correctly.
    /// </summary>
    /// <returns>The last reserved sequence number.</returns>
    private async Task<long> ReserveSequencesAsync(int bucket, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        SequenceLane lane = _lanes[bucket];
        bool alone;
        lock (lane)
        {
            alone = lane.TryStartAlone();
        }

        if (!alone)
        {
            return await QueueReservation(lane, count, cancellationToken).ConfigureAwait(false);
        }

        // An idle bucket sends the caller's update directly, with its own token: no waiter, no
        // batch and no thread-pool hop. The client is awaited here, not through another async
        // method, so this path keeps the single async frame it had before coalescing, whether the
        // update completes synchronously or not.
        try
        {
            UpdateItemResponse response = await _client.UpdateItemAsync(CreateSequenceUpdate(bucket, count), cancellationToken)
                .ConfigureAwait(false);
            return DynamoDbOutboxSchema.ReadNumber(response.Attributes, DynamoDbOutboxSchema.Sequence);
        }
        finally
        {
            // Callers that queued behind this update share the next one; this caller does not wait for it.
            SequenceBatch? next;
            lock (lane)
            {
                next = lane.TakeBatch();
            }

            if (next is not null)
            {
                _ = SendBatchesAsync(lane, next);
            }
        }
    }

    private Task<long> QueueReservation(SequenceLane lane, int count, CancellationToken cancellationToken)
    {
        var waiter = new SequenceWaiter(lane, count, cancellationToken);
        if (cancellationToken.CanBeCanceled)
        {
            // Registered before queueing: a token cancelled in between completes the waiter,
            // which is then never queued.
            waiter.Registration = cancellationToken.UnsafeRegister(
                static state => ((SequenceWaiter)state!).Cancel(), waiter);
        }

        SequenceBatch? batch;
        lock (lane)
        {
            if (waiter.Cancelled)
            {
                return waiter.Task;
            }

            lane.Queued.Add(waiter);
            batch = lane.Sending ? null : lane.TakeBatch();
        }

        if (batch is not null)
        {
            // Every failure completes the waiters, so the lane task never faults.
            _ = SendBatchesAsync(lane, batch);
        }

        return waiter.Task;
    }

    private async Task SendBatchesAsync(SequenceLane lane, SequenceBatch? batch)
    {
        while (batch is not null)
        {
            try
            {
                long last = await UpdateSequenceAsync(lane.Bucket, batch.Total, batch.CancellationToken)
                    .ConfigureAwait(false);
                long next = last - batch.Total + 1;
                foreach (SequenceWaiter waiter in batch.Waiters)
                {
                    next += waiter.Count;
                    // A waiter that cancelled meanwhile leaves its slice as a gap, as an
                    // abandoned reservation always has.
                    waiter.TrySetResult(next - 1);
                }
            }
            catch (Exception failure)
            {
                foreach (SequenceWaiter waiter in batch.Waiters)
                {
                    if (failure is OperationCanceledException && waiter.Token.IsCancellationRequested)
                    {
                        waiter.TrySetCanceled(waiter.Token);
                    }
                    else
                    {
                        waiter.TrySetException(failure);
                    }
                }
            }

            foreach (SequenceWaiter waiter in batch.Waiters)
            {
                waiter.Registration.Unregister();
            }

            lock (lane)
            {
                batch = lane.TakeBatch();
            }
        }
    }

    private async Task<long> UpdateSequenceAsync(int bucket, long count, CancellationToken cancellationToken)
    {
        UpdateItemResponse response = await _client.UpdateItemAsync(CreateSequenceUpdate(bucket, count), cancellationToken)
            .ConfigureAwait(false);
        return DynamoDbOutboxSchema.ReadNumber(response.Attributes, DynamoDbOutboxSchema.Sequence);
    }

    private UpdateItemRequest CreateSequenceUpdate(int bucket, long count)
    {
        return new UpdateItemRequest
        {
            TableName = _schema.TableName,
            Key = _schema.SequenceKey(bucket),
            // ADD creates the counter at zero first, so the first sequence number is one.
            UpdateExpression = "ADD #sequence :count",
            ExpressionAttributeNames = new Dictionary<string, string> { ["#sequence"] = DynamoDbOutboxSchema.Sequence },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":count"] = DynamoDbOutboxSchema.Number(count)
            },
            ReturnValues = ReturnValue.UPDATED_NEW
        };
    }

    /// <summary>One bucket's counter: the callers waiting for the next update. Locked on itself.</summary>
    private sealed class SequenceLane(int bucket)
    {
        public int Bucket
        {
            get;
        } = bucket;

        public List<SequenceWaiter> Queued
        {
            get;
        } = [];

        /// <summary>Whether an update is in flight; only its sender takes the next batch.</summary>
        public bool Sending
        {
            get; private set;
        }

        /// <summary>Marks an idle lane as sending for a caller that updates alone. Call under the lock.</summary>
        public bool TryStartAlone()
        {
            // An idle lane has an empty queue: whoever last sent drained it before going idle.
            if (Sending)
            {
                return false;
            }

            Sending = true;
            return true;
        }

        /// <summary>Moves the queue into a batch, or marks the lane idle when it is empty. Call under the lock.</summary>
        public SequenceBatch? TakeBatch()
        {
            if (Queued.Count == 0)
            {
                Sending = false;
                return null;
            }

            Sending = true;
            var batch = new SequenceBatch([.. Queued]);
            Queued.Clear();
            return batch;
        }
    }

    /// <summary>The callers that share one counter update.</summary>
    private sealed class SequenceBatch
    {
        // Never disposed: an unlinked source without a timer holds nothing to release, and
        // disposing it would race a late cancellation.
        private readonly CancellationTokenSource? _cancellation;
        private int _live;

        public SequenceBatch(SequenceWaiter[] waiters)
        {
            Waiters = waiters;
            _live = waiters.Length;
            foreach (SequenceWaiter waiter in waiters)
            {
                Total += waiter.Count;
                waiter.Batch = this;
            }

            // A caller alone cancels the update with its own token. A shared update is
            // cancelled only once every caller in it has given up.
            if (waiters.Length == 1)
            {
                CancellationToken = waiters[0].Token;
            }
            else
            {
                _cancellation = new CancellationTokenSource();
                CancellationToken = _cancellation.Token;
            }
        }

        public SequenceWaiter[] Waiters
        {
            get;
        }

        public long Total
        {
            get;
        }

        public CancellationToken CancellationToken
        {
            get;
        }

        /// <summary>Returns the source to cancel when the last caller in the batch gave up. Call under the lane lock.</summary>
        public CancellationTokenSource? Abandon()
        {
            return --_live == 0 ? _cancellation : null;
        }
    }

    private sealed class SequenceWaiter(SequenceLane lane, int count, CancellationToken token)
        : TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public int Count
        {
            get;
        } = count;

        public CancellationToken Token
        {
            get;
        } = token;

        public CancellationTokenRegistration Registration
        {
            get; set;
        }

        /// <summary>The update this caller shares, once it was sent. Written under the lane lock.</summary>
        public SequenceBatch? Batch
        {
            get; set;
        }

        /// <summary>Whether the caller gave up. Written under the lane lock.</summary>
        public bool Cancelled
        {
            get; private set;
        }

        public void Cancel()
        {
            CancellationTokenSource? abandoned = null;
            lock (lane)
            {
                if (Task.IsCompleted)
                {
                    return;
                }

                Cancelled = true;
                if (Batch is null)
                {
                    // Still queued (or not yet): drop it so the next update does not reserve its numbers.
                    lane.Queued.Remove(this);
                }
                else
                {
                    abandoned = Batch.Abandon();
                }
            }

            // The shared update is cancelled before the caller observes its own cancellation.
            abandoned?.Cancel();
            TrySetCanceled(Token);
        }
    }

    private TransactWriteItem CreatePut(OutboxMessage message, long sequence)
    {
        return new()
        {
            Put = new Put
            {
                TableName = _schema.TableName,
                Item = _schema.ToItem(message, sequence, _options.BucketCount),
                // A counter that was reset or deleted hands out numbers again. Refusing the write
                // fails the business transaction instead of overwriting a pending message.
                ConditionExpression = "attribute_not_exists(#pk)",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#pk"] = _schema.PartitionKeyName },
                // The refusal then says which message holds the number: this one, written by an
                // earlier attempt, or another one, which is the overwrite the condition prevents.
                ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD
            }
        };
    }
}
