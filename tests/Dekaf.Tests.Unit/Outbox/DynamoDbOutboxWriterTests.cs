using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Dekaf.Outbox;
using Dekaf.Outbox.DynamoDB;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Dekaf.Tests.Unit.Outbox;

public sealed class DynamoDbOutboxWriterTests
{
    private static readonly DynamoDbOutboxOptions s_options = new() { TableName = "outbox" };

    [Test]
    public async Task Items_ReserveOncePerBucket_AndNumberEachBucketInListOrder()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        List<string> reservations = CountSequences(client, new Dictionary<string, long> { ["OUTBOX#SEQUENCE#5"] = 10 });
        var writer = new DynamoDbOutboxWriter(client, s_options);
        OutboxMessage[] messages = [Message(5), Message(2), Message(5), Message(2), Message(5)];

        IReadOnlyList<TransactWriteItem> items = await writer.CreateTransactWriteItemsAsync(messages);

        // One atomic counter update per bucket, however many messages it has.
        await Assert.That(string.Join(' ', reservations.Order(StringComparer.Ordinal)))
            .IsEqualTo("OUTBOX#SEQUENCE#2+2 OUTBOX#SEQUENCE#5+3");
        await Assert.That(string.Join(' ', items.Select(item => $"{item.Put.Item["PK"].S}/{item.Put.Item["SK"].S}")))
            .IsEqualTo(
                "OUTBOX#MESSAGES#5/0000000000000000011 OUTBOX#MESSAGES#2/0000000000000000001 " +
                "OUTBOX#MESSAGES#5/0000000000000000012 OUTBOX#MESSAGES#2/0000000000000000002 " +
                "OUTBOX#MESSAGES#5/0000000000000000013");
        await Assert.That(items.Select((item, index) => item.Put.Item["MessageId"].S == messages[index].MessageId.ToString())
            .All(same => same)).IsTrue();
    }

    [Test]
    public async Task Item_RefusesToOverwriteAPendingMessage_AndCarriesTheBucketCount()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        CountSequences(client);
        var writer = new DynamoDbOutboxWriter(client, new DynamoDbOutboxOptions
        {
            TableName = "outbox",
            PartitionKeyAttributeName = "pk",
            BucketCount = 16
        });

        Put put = (await writer.CreateTransactWriteItemAsync(Message(12))).Put;

        await Assert.That(put.TableName).IsEqualTo("outbox");
        await Assert.That(put.ConditionExpression).IsEqualTo("attribute_not_exists(#pk)");
        await Assert.That(put.ExpressionAttributeNames["#pk"]).IsEqualTo("pk");
        await Assert.That(put.Item["BucketCount"].N).IsEqualTo("16");
    }

    [Test]
    public async Task EmptyList_MakesNoRequest()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var writer = new DynamoDbOutboxWriter(client, s_options);

        await Assert.That(await writer.CreateTransactWriteItemsAsync([])).IsEmpty();
        await writer.EnqueueAsync([]);

        await Assert.That(client.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task MessageOutsideTheBucketRange_IsRejectedBeforeAnyRequest()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var writer = new DynamoDbOutboxWriter(client, s_options);

        await Assert.That(async () => await writer.CreateTransactWriteItemsAsync([Message(0), Message(8)]))
            .Throws<ArgumentException>();
        await Assert.That(async () => await writer.CreateTransactWriteItemAsync(Message(-1))).Throws<ArgumentException>();
        await Assert.That(client.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task Enqueue_WritesOneMessageWithAPut_AndSeveralWithOneTransaction()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        CountSequences(client);
        IOutboxBucketNotifier notifier = Substitute.For<IOutboxBucketNotifier>();
        var writer = new DynamoDbOutboxWriter(client, s_options, notifier);

        await writer.EnqueueAsync(Message(1));
        // A one-message list is a put too: a one-item transaction costs twice the write units.
        await writer.EnqueueAsync([Message(5)]);
        await writer.EnqueueAsync([Message(1), Message(3)]);

        await client.Received(1).PutItemAsync(
            Arg.Is<PutItemRequest>(request => request.ConditionExpression == "attribute_not_exists(#pk)"
                && request.Item["PK"].S == "OUTBOX#MESSAGES#1" && request.Item["SK"].S == "0000000000000000001"),
            Arg.Any<CancellationToken>());
        await client.Received(1).PutItemAsync(
            Arg.Is<PutItemRequest>(request => request.ConditionExpression == "attribute_not_exists(#pk)"
                && request.Item["PK"].S == "OUTBOX#MESSAGES#5"),
            Arg.Any<CancellationToken>());
        notifier.Received(1).NotifyCommitted(5);
        await client.Received(1).TransactWriteItemsAsync(
            Arg.Is<TransactWriteItemsRequest>(request => request.TransactItems.Count == 2),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Enqueue_NotifiesTheRelay_OnlyAfterTheWriteSucceeded()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        CountSequences(client);
        client.PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ProvisionedThroughputExceededException("throttled"));
        IOutboxBucketNotifier notifier = Substitute.For<IOutboxBucketNotifier>();
        var writer = new DynamoDbOutboxWriter(client, s_options, notifier);

        await Assert.That(async () => await writer.EnqueueAsync(Message(1)))
            .Throws<ProvisionedThroughputExceededException>();
        await Assert.That(notifier.ReceivedCalls()).IsEmpty();

        await writer.EnqueueAsync([Message(4), Message(6), Message(4)]);
        notifier.Received(1).NotifyCommitted(Arg.Is<IReadOnlySet<int>>(buckets => buckets.Count == 2 && buckets.Contains(4) && buckets.Contains(6)));
    }

    [Test]
    public async Task Enqueue_TreatsARetriedPutOfItsOwnMessage_AsStored()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        CountSequences(client);
        IOutboxBucketNotifier notifier = Substitute.For<IOutboxBucketNotifier>();
        var writer = new DynamoDbOutboxWriter(client, s_options, notifier);
        OutboxMessage message = Message(2);
        // The first attempt was applied, its response was lost, and the AWS SDK retried:
        // the retry is refused by the very item the first attempt wrote.
        client.PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(call =>
            new ConditionalCheckFailedException("The conditional request failed")
            {
                Item = call.Arg<PutItemRequest>().Item
            });

        await writer.EnqueueAsync(message);

        notifier.Received(1).NotifyCommitted(2);
        await client.Received(1).PutItemAsync(
            Arg.Is<PutItemRequest>(request =>
                request.ReturnValuesOnConditionCheckFailure == ReturnValuesOnConditionCheckFailure.ALL_OLD),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Enqueue_StillFails_WhenTheSequenceNumberHoldsAnotherMessage()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        CountSequences(client);
        IOutboxBucketNotifier notifier = Substitute.For<IOutboxBucketNotifier>();
        var writer = new DynamoDbOutboxWriter(client, s_options, notifier);
        client.PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(
            new ConditionalCheckFailedException("The conditional request failed")
            {
                Item = new Dictionary<string, AttributeValue> { ["MessageId"] = new() { S = Guid.NewGuid().ToString() } }
            });

        // A reset counter handed out a number that a pending message still holds.
        await Assert.That(async () => await writer.EnqueueAsync(Message(2))).Throws<ConditionalCheckFailedException>();
        await Assert.That(notifier.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task EnqueueOfSeveral_SendsOneIdempotencyToken_SoARetryOfAnAppliedTransactionSucceeds()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        CountSequences(client);
        var tokens = new List<string>();
        client.TransactWriteItemsAsync(Arg.Do<TransactWriteItemsRequest>(request => tokens.Add(request.ClientRequestToken)),
            Arg.Any<CancellationToken>()).Returns(new TransactWriteItemsResponse());
        var writer = new DynamoDbOutboxWriter(client, s_options);

        await writer.EnqueueAsync([Message(1), Message(3)]);
        await writer.EnqueueAsync([Message(1), Message(3)]);

        // Explicit, not left to the SDK: the guarantee must not rest on its defaults. One
        // token per call, so two calls never collapse into one transaction either.
        await Assert.That(tokens.Count).IsEqualTo(2);
        await Assert.That(tokens.All(token => !string.IsNullOrEmpty(token))).IsTrue();
        await Assert.That(tokens[0]).IsNotEqualTo(tokens[1]);
    }

    [Test]
    public async Task EnqueueOfSeveral_TreatsATransactionRefusedByItsOwnItems_AsStored()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        CountSequences(client);
        IOutboxBucketNotifier notifier = Substitute.For<IOutboxBucketNotifier>();
        var writer = new DynamoDbOutboxWriter(client, s_options, notifier);
        // The first attempt committed and its response was lost; the token has expired or a
        // retry policy outside the SDK sent the transaction again.
        client.TransactWriteItemsAsync(Arg.Any<TransactWriteItemsRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(call => new TransactionCanceledException("Transaction cancelled")
            {
                CancellationReasons =
                [
                    .. call.Arg<TransactWriteItemsRequest>().TransactItems.Select(item => new CancellationReason
                    {
                        Code = "ConditionalCheckFailed",
                        Item = item.Put.Item
                    })
                ]
            });

        await writer.EnqueueAsync([Message(4), Message(6)]);

        notifier.Received(1).NotifyCommitted(Arg.Is<IReadOnlySet<int>>(buckets => buckets.Count == 2));
        await client.Received(1).TransactWriteItemsAsync(
            Arg.Is<TransactWriteItemsRequest>(request => request.TransactItems.All(item =>
                item.Put.ReturnValuesOnConditionCheckFailure == ReturnValuesOnConditionCheckFailure.ALL_OLD)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("foreign-item")]
    [Arguments("other-reason")]
    [Arguments("partly-refused")]
    public async Task EnqueueOfSeveral_StillFails_WhenTheTransactionWasNotItsOwnRetry(string scenario)
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        CountSequences(client);
        IOutboxBucketNotifier notifier = Substitute.For<IOutboxBucketNotifier>();
        var writer = new DynamoDbOutboxWriter(client, s_options, notifier);
        client.TransactWriteItemsAsync(Arg.Any<TransactWriteItemsRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(call =>
            {
                List<TransactWriteItem> puts = call.Arg<TransactWriteItemsRequest>().TransactItems;
                var own = new CancellationReason { Code = "ConditionalCheckFailed", Item = puts[0].Put.Item };
                return new TransactionCanceledException("Transaction cancelled")
                {
                    CancellationReasons =
                    [
                        own,
                        scenario switch
                        {
                            // A reset counter handed out a number that another message holds.
                            "foreign-item" => new CancellationReason
                            {
                                Code = "ConditionalCheckFailed",
                                Item = new Dictionary<string, AttributeValue> { ["MessageId"] = new() { S = Guid.NewGuid().ToString() } }
                            },
                            "other-reason" => new CancellationReason { Code = "ThrottlingError" },
                            _ => new CancellationReason { Code = "None" }
                        }
                    ]
                };
            });

        await Assert.That(async () => await writer.EnqueueAsync([Message(4), Message(6)]))
            .Throws<TransactionCanceledException>();
        await Assert.That(notifier.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task NotifyCommitted_UsesBucketHintsWhereTheNotifierTakesThem()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        IOutboxBucketNotifier bucketNotifier = Substitute.For<IOutboxBucketNotifier>();
        IOutboxNotifier plainNotifier = Substitute.For<IOutboxNotifier>();

        new DynamoDbOutboxWriter(client, s_options, bucketNotifier).NotifyCommitted(Message(3));
        new DynamoDbOutboxWriter(client, s_options, bucketNotifier).NotifyCommitted([Message(7)]);
        new DynamoDbOutboxWriter(client, s_options, plainNotifier).NotifyCommitted(Message(3));
        new DynamoDbOutboxWriter(client, s_options, plainNotifier).NotifyCommitted([Message(3), Message(4)]);
        // A process that only enqueues has no relay to wake.
        new DynamoDbOutboxWriter(client, s_options).NotifyCommitted(Message(3));
        new DynamoDbOutboxWriter(client, s_options).NotifyCommitted([Message(3), Message(4)]);

        bucketNotifier.Received(1).NotifyCommitted(3);
        bucketNotifier.Received(1).NotifyCommitted(7);
        plainNotifier.Received(2).NotifyCommitted();
        await Assert.That(client.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task ConcurrentReservations_ShareTheNextUpdate_InContiguousSlices()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var gate = new GatedSequences(client);
        var writer = new DynamoDbOutboxWriter(client, s_options);

        ValueTask<TransactWriteItem> first = writer.CreateTransactWriteItemAsync(Message(3));
        await gate.WaitForRequestsAsync(1);
        ValueTask<TransactWriteItem> second = writer.CreateTransactWriteItemAsync(Message(3));
        ValueTask<IReadOnlyList<TransactWriteItem>> third = writer.CreateTransactWriteItemsAsync([Message(3), Message(3)]);
        ValueTask<TransactWriteItem> fourth = writer.CreateTransactWriteItemAsync(Message(3));
        ValueTask<TransactWriteItem> otherBucket = writer.CreateTransactWriteItemAsync(Message(4));
        await gate.WaitForRequestsAsync(2);

        gate.Release(0);
        await gate.WaitForRequestsAsync(3);
        gate.Release(1);
        gate.Release(2);

        await Assert.That(SequenceOf(await first)).IsEqualTo(1);
        await Assert.That(SequenceOf(await second)).IsEqualTo(2);
        await Assert.That(string.Join(' ', (await third).Select(SequenceOf))).IsEqualTo("3 4");
        await Assert.That(SequenceOf(await fourth)).IsEqualTo(5);
        await Assert.That(SequenceOf(await otherBucket)).IsEqualTo(1);
        // The three callers that queued behind the first update shared one update of four.
        await Assert.That(string.Join(' ', gate.Reservations))
            .IsEqualTo("OUTBOX#SEQUENCE#3+1 OUTBOX#SEQUENCE#4+1 OUTBOX#SEQUENCE#3+4");
    }

    [Test]
    public async Task UncontendedReservations_SendOneUpdateEach_InCallOrder()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        List<string> reservations = CountSequences(client);
        var writer = new DynamoDbOutboxWriter(client, s_options);

        long firstSequence = SequenceOf(await writer.CreateTransactWriteItemAsync(Message(1)));
        long secondSequence = SequenceOf(await writer.CreateTransactWriteItemAsync(Message(1)));

        await Assert.That(firstSequence).IsEqualTo(1);
        await Assert.That(secondSequence).IsEqualTo(2);
        await Assert.That(reservations.Count).IsEqualTo(2);
    }

    [Test]
    public async Task QueuedReservation_Cancelled_IsLeftOutOfTheNextUpdate()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var gate = new GatedSequences(client);
        var writer = new DynamoDbOutboxWriter(client, s_options);
        using var cancellation = new CancellationTokenSource();

        ValueTask<TransactWriteItem> first = writer.CreateTransactWriteItemAsync(Message(0));
        await gate.WaitForRequestsAsync(1);
        ValueTask<TransactWriteItem> cancelled = writer.CreateTransactWriteItemAsync(Message(0), cancellation.Token);
        ValueTask<TransactWriteItem> kept = writer.CreateTransactWriteItemAsync(Message(0));
        await cancellation.CancelAsync();

        await Assert.That(async () => await cancelled).Throws<OperationCanceledException>();
        gate.Release(0);
        await gate.WaitForRequestsAsync(2);
        gate.Release(1);

        await Assert.That(SequenceOf(await first)).IsEqualTo(1);
        await Assert.That(SequenceOf(await kept)).IsEqualTo(2);
        await Assert.That(string.Join(' ', gate.Reservations)).IsEqualTo("OUTBOX#SEQUENCE#0+1 OUTBOX#SEQUENCE#0+1");
    }

    [Test]
    public async Task SharedUpdate_IsCancelledOnlyWhenEveryCallerInItGivesUp()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var gate = new GatedSequences(client);
        var writer = new DynamoDbOutboxWriter(client, s_options);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();

        ValueTask<TransactWriteItem> leader = writer.CreateTransactWriteItemAsync(Message(0));
        await gate.WaitForRequestsAsync(1);
        ValueTask<TransactWriteItem> firstShared = writer.CreateTransactWriteItemAsync(Message(0), firstCancellation.Token);
        ValueTask<TransactWriteItem> secondShared = writer.CreateTransactWriteItemAsync(Message(0), secondCancellation.Token);
        gate.Release(0);
        await gate.WaitForRequestsAsync(2);

        await firstCancellation.CancelAsync();
        await Assert.That(async () => await firstShared).Throws<OperationCanceledException>();
        await Assert.That(gate.Tokens[1].IsCancellationRequested).IsFalse();

        await secondCancellation.CancelAsync();
        await Assert.That(async () => await secondShared).Throws<OperationCanceledException>();
        await Assert.That(gate.Tokens[1].IsCancellationRequested).IsTrue();

        await Assert.That(SequenceOf(await leader)).IsEqualTo(1);
        gate.Release(1);
        // The lane is free again once the abandoned update ends.
        ValueTask<TransactWriteItem> after = writer.CreateTransactWriteItemAsync(Message(0));
        await gate.WaitForRequestsAsync(3);
        gate.Release(2);
        await Assert.That(SequenceOf(await after)).IsEqualTo(4);
    }

    [Test]
    public async Task SharedUpdate_Failure_ReachesEveryCaller_AndTheBucketRecovers()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var gate = new GatedSequences(client);
        var writer = new DynamoDbOutboxWriter(client, s_options);

        ValueTask<TransactWriteItem> leader = writer.CreateTransactWriteItemAsync(Message(0));
        await gate.WaitForRequestsAsync(1);
        ValueTask<TransactWriteItem> firstShared = writer.CreateTransactWriteItemAsync(Message(0));
        ValueTask<TransactWriteItem> secondShared = writer.CreateTransactWriteItemAsync(Message(0));
        gate.Release(0);
        await gate.WaitForRequestsAsync(2);
        gate.Fail(1, new ProvisionedThroughputExceededException("throttled"));

        await Assert.That(SequenceOf(await leader)).IsEqualTo(1);
        await Assert.That(async () => await firstShared).Throws<ProvisionedThroughputExceededException>();
        await Assert.That(async () => await secondShared).Throws<ProvisionedThroughputExceededException>();

        ValueTask<TransactWriteItem> after = writer.CreateTransactWriteItemAsync(Message(0));
        await gate.WaitForRequestsAsync(3);
        gate.Release(2);
        await Assert.That(SequenceOf(await after)).IsEqualTo(2);
    }

    private static long SequenceOf(TransactWriteItem item)
    {
        return long.Parse(item.Put.Item["SK"].S, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Atomic counters whose updates each wait for the test to release them, so a test controls
    /// which update is in flight. A released update applies its <c>ADD</c> at release time.
    /// </summary>
    private sealed class GatedSequences
    {
        private readonly Dictionary<string, long> _counters = [];
        private readonly List<(UpdateItemRequest Request, TaskCompletionSource<UpdateItemResponse> Response)> _requests = [];
        private readonly SemaphoreSlim _arrived = new(0);
        private int _observed;

        public GatedSequences(IAmazonDynamoDB client)
        {
            client.UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var response = new TaskCompletionSource<UpdateItemResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_requests)
                {
                    _requests.Add((call.Arg<UpdateItemRequest>(), response));
                    Tokens.Add(call.Arg<CancellationToken>());
                }

                _arrived.Release();
                return response.Task;
            });
        }

        /// <summary>The partition and count of each update, in the order they were sent.</summary>
        public List<string> Reservations
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests.Select(entry => $"{entry.Request.Key["PK"].S}+{entry.Request.ExpressionAttributeValues[":count"].N}")];
                }
            }
        }

        public List<CancellationToken> Tokens { get; } = [];

        public async Task WaitForRequestsAsync(int count)
        {
            while (_observed < count)
            {
                if (!await _arrived.WaitAsync(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException($"Expected {count} counter updates; saw {_observed}.");
                }

                _observed++;
            }
        }

        public void Release(int index)
        {
            (UpdateItemRequest request, TaskCompletionSource<UpdateItemResponse> response) = _requests[index];
            string partition = request.Key["PK"].S;
            long next = _counters.GetValueOrDefault(partition)
                + long.Parse(request.ExpressionAttributeValues[":count"].N, CultureInfo.InvariantCulture);
            _counters[partition] = next;
            response.SetResult(new UpdateItemResponse
            {
                Attributes = new Dictionary<string, AttributeValue>
                {
                    ["Sequence"] = new() { N = next.ToString(CultureInfo.InvariantCulture) }
                }
            });
        }

        public void Fail(int index, Exception failure)
        {
            _requests[index].Response.SetException(failure);
        }
    }

    /// <summary>Atomic counters, as <c>ADD</c> with <c>UPDATED_NEW</c> behaves.</summary>
    private static List<string> CountSequences(IAmazonDynamoDB client, Dictionary<string, long>? counters = null)
    {
        counters ??= [];
        var reservations = new List<string>();
        client.UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            UpdateItemRequest request = call.Arg<UpdateItemRequest>();
            string partition = (request.Key.TryGetValue("PK", out AttributeValue? key) ? key : request.Key["pk"]).S;
            long count = long.Parse(request.ExpressionAttributeValues[":count"].N, CultureInfo.InvariantCulture);
            lock (counters)
            {
                reservations.Add($"{partition}+{count}");
                long next = counters.GetValueOrDefault(partition) + count;
                counters[partition] = next;
                return new UpdateItemResponse
                {
                    Attributes = new Dictionary<string, AttributeValue>
                    {
                        ["Sequence"] = new() { N = next.ToString(CultureInfo.InvariantCulture) }
                    }
                };
            }
        });
        return reservations;
    }

    private static OutboxMessage Message(int bucket)
    {
        return new()
        {
            MessageId = Guid.NewGuid(),
            Bucket = bucket,
            Topic = "orders",
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
    }
}
