using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Dekaf.Outbox;
using Dekaf.Outbox.DynamoDB;
using NSubstitute;

namespace Dekaf.Tests.Unit.Outbox;

/// <summary>
/// Request shapes and failure paths that DynamoDB Local cannot be made to produce on demand:
/// a write refused between the read and the write, throttled batch deletes, paged reads.
/// The expressions themselves are verified against DynamoDB Local in the integration suite.
/// </summary>
public sealed class DynamoDbOutboxStoreTests
{
    private static readonly DynamoDbOutboxOptions s_options = new() { TableName = "outbox" };
    private static readonly DateTimeOffset s_now = new(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);

    private const string KeepCondition = "#owner = :me AND #expires = :seen AND #expires <= :expiry";

    private const string ReleaseCondition = "#owner = :me AND #expires = :seen";

    private static readonly string s_leaseExpiry = s_now.AddSeconds(20).UtcTicks.ToString(CultureInfo.InvariantCulture);

    private static readonly string s_nowTicks = s_now.UtcTicks.ToString(CultureInfo.InvariantCulture);

    private static readonly OutboxLeaseRequest s_request = new()
    {
        RelayId = "relay-a",
        BucketCount = 8,
        LeaseDuration = TimeSpan.FromSeconds(30)
    };

    [Test]
    public async Task SteadyStateRound_IsOneHeartbeat_OneConsistentRead_AndOneRenewalPerOwnedBucket()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        ReturnCoordination(client, [.. Leases("relay-a", 0, 3), .. Leases("relay-b", 4, 7), Relay("relay-a"), Relay("relay-b")]);
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(s_request);

        await Assert.That(string.Join(',', owned)).IsEqualTo("0,1,2,3");
        await client.Received(1).PutItemAsync(
            Arg.Is<PutItemRequest>(request => request.Item["SK"].S == "RELAY#relay-a"), Arg.Any<CancellationToken>());
        await client.Received(1).QueryAsync(
            Arg.Is<QueryRequest>(request => request.ConsistentRead == true), Arg.Any<CancellationToken>());
        // Renewals only, each guarded by owner and by the expiry this round read: nothing
        // here can be refused by a healthy peer, and a straggler from an older round is.
        await client.Received(4).UpdateItemAsync(
            Arg.Is<UpdateItemRequest>(request => request.ConditionExpression == KeepCondition
                && request.UpdateExpression == "SET #expires = :expiry"
                && request.ExpressionAttributeValues[":seen"].N == s_leaseExpiry),
            Arg.Any<CancellationToken>());
        await client.Received(4).UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RefusedClaim_IsNotReportedAsOwned()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        ReturnCoordination(client, []);
        RefuseLeaseWrites(client, bucket: 2);
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(s_request);

        // A peer claimed bucket 2 between this relay's read and its write.
        await Assert.That(string.Join(',', owned)).IsEqualTo("0,1,3,4,5,6,7");
        await client.Received(8).UpdateItemAsync(
            Arg.Is<UpdateItemRequest>(request => request.ConditionExpression
                == "attribute_not_exists(#owner) OR attribute_not_exists(#expires) OR #expires <= :now"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RefusedRenewalDuringAcquisition_DropsTheBucket()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        ReturnCoordination(client, [.. Leases("relay-a", 0, 7), Relay("relay-a")]);
        RefuseLeaseWrites(client, bucket: 5);
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(s_request);

        await Assert.That(string.Join(',', owned)).IsEqualTo("0,1,2,3,4,6,7");
    }

    [Test]
    public async Task CoordinationRead_FollowsEveryPage_BeforePlanning()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var lastKey = new Dictionary<string, AttributeValue> { ["SK"] = new() { S = "LEASE#0000000003" } };
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(
            new QueryResponse { Items = [.. Leases("relay-a", 0, 3)], LastEvaluatedKey = lastKey },
            new QueryResponse { Items = [.. Leases("relay-b", 4, 7), Relay("relay-a"), Relay("relay-b")] });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(s_request);

        // Stopping at the first page would hide the peer and send claims at its buckets.
        await Assert.That(string.Join(',', owned)).IsEqualTo("0,1,2,3");
        await client.Received(1).QueryAsync(
            Arg.Is<QueryRequest>(request => ReferenceEquals(request.ExclusiveStartKey, lastKey)),
            Arg.Any<CancellationToken>());
        await client.DidNotReceive().UpdateItemAsync(
            Arg.Is<UpdateItemRequest>(request => request.ConditionExpression != KeepCondition),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Renewal_RequiresOwnerAndAnUnexpiredLease_AndHeartbeatsOnlyWhenEveryLeaseWasRenewed()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        await Assert.That(await store.RenewBucketLeasesAsync(s_request, [1, 6])).IsTrue();
        await client.Received(2).UpdateItemAsync(
            Arg.Is<UpdateItemRequest>(request => request.ConditionExpression
                    == "#owner = :me AND #expires > :now AND #expires <= :expiry"
                && request.ExpressionAttributeValues[":now"].N == s_nowTicks
                && request.ExpressionAttributeValues[":expiry"].N
                    == (s_now + s_request.LeaseDuration).UtcTicks.ToString(CultureInfo.InvariantCulture)),
            Arg.Any<CancellationToken>());
        await client.Received(1).PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>());

        client.ClearReceivedCalls();
        RefuseLeaseWrites(client, bucket: 6);
        await Assert.That(await store.RenewBucketLeasesAsync(s_request, [1, 6])).IsFalse();
        // A relay that lost a bucket must not look alive on the strength of this renewal.
        await client.DidNotReceive().PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Release_IsGuardedByOwner_SurvivesATakeoverAfterItsRead_AndTombstonesTheHeartbeat()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        // The second answer is what the release re-reads: the straggler it guards against did
        // not land, so nothing of this relay is left.
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(
            new QueryResponse { Items = [.. Leases("relay-a", 0, 1), .. Leases("relay-b", 2, 3)] },
            new QueryResponse { Items = [.. Leases("relay-b", 2, 3)] });
        RefuseLeaseWrites(client, bucket: 1);
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        await store.ReleaseBucketLeasesAsync(s_request, previousBuckets: [0, 1, 2, 3]);

        // Only this relay's leases, whatever the hint lists, and each write names the owner.
        await client.Received(2).UpdateItemAsync(
            Arg.Is<UpdateItemRequest>(request => request.ConditionExpression == ReleaseCondition
                && request.UpdateExpression == "SET #expires = :now REMOVE #owner"
                && request.ExpressionAttributeValues[":me"].S == "relay-a"
                && request.ExpressionAttributeValues[":seen"].N == s_leaseExpiry),
            Arg.Any<CancellationToken>());
        await client.Received(2).UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>());
        // The record stays behind, stamped: a deleted one could not refuse the heartbeat of
        // the round this stop cancelled, and that heartbeat would revive the relay.
        await client.Received(1).PutItemAsync(
            Arg.Is<PutItemRequest>(request => request.Item["SK"].S == "RELAY#relay-a"
                && request.Item.ContainsKey("StoppedAtUtc")),
            Arg.Any<CancellationToken>());
        await client.DidNotReceive().DeleteItemAsync(Arg.Any<DeleteItemRequest>(), Arg.Any<CancellationToken>());
        // The second read is the one that proves a straggler did not undo the first pass.
        await client.Received(2).QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Release_StampsTheRelayStopped_BeforeItTouchesALease_SoAFailedLeaseWriteCannotSkipIt()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var calls = new List<string>();
        ReturnCoordination(client, [.. Leases("relay-a", 0, 1)]);
        client.PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            lock (calls)
            {
                calls.Add(call.Arg<PutItemRequest>().Item.ContainsKey("StoppedAtUtc") ? "stopped" : "heartbeat");
            }

            return new PutItemResponse();
        });
        client.UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>())
            .Returns<UpdateItemResponse>(_ =>
            {
                lock (calls)
                {
                    calls.Add("lease");
                }

                throw new ProvisionedThroughputExceededException("Throttled");
            });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        await Assert.That(async () => await store.ReleaseBucketLeasesAsync(s_request, previousBuckets: [0, 1]))
            .Throws<ProvisionedThroughputExceededException>();

        // Freed or not, the leases end within one lease duration. A heartbeat left alive next
        // to freed leases is what holds a handover up: peers keep the buckets for its rank.
        await Assert.That(calls[0]).IsEqualTo("stopped");
        await Assert.That(calls).Contains("lease");
    }

    [Test]
    public async Task ShutdownDeadlineDuringRelease_TombstoneStillWritten()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        using var deadline = new CancellationTokenSource();
        int stopped = 0;
        ReturnCoordination(client, [.. Leases("relay-a", 0, 1)]);
        client.PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (call.Arg<PutItemRequest>().Item.ContainsKey("StoppedAtUtc"))
            {
                Interlocked.Increment(ref stopped);
            }

            return new PutItemResponse();
        });
        // The host's shutdown deadline fires while the leases are being handed back.
        client.UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>())
            .Returns<UpdateItemResponse>(call =>
            {
                deadline.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return new UpdateItemResponse();
            });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        await Assert.That(async () => await store.ReleaseBucketLeasesAsync(s_request, [0, 1], deadline.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(stopped).IsEqualTo(1);
    }

    [Test]
    public async Task ClockSetBack_DoesNotMoveALeaseBackwards_AndDoesNotReportItOwned()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        // Bucket 5 was renewed while this host's clock ran 25 s ahead: its expiry lies beyond
        // anything a round at the corrected time would write.
        Dictionary<string, AttributeValue> ahead = Leases("relay-a", 5, 5).Single();
        ahead["ExpiresAtUtc"] = DynamoDbOutboxSchema.Number(s_now.AddSeconds(45).UtcTicks);
        ReturnCoordination(client, [.. Leases("relay-a", 0, 4), ahead, .. Leases("relay-a", 6, 7), Relay("relay-a")]);
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(s_request);

        // The relay trusts a kept lease for a whole lease duration from now, which the later
        // expiry it would leave in place cannot promise on a peer's clock.
        await Assert.That(string.Join(',', owned)).IsEqualTo("0,1,2,3,4,6,7");
        // Not sent rather than sent and refused: a refusal is billed and reported as an error.
        await client.DidNotReceive().UpdateItemAsync(
            Arg.Is<UpdateItemRequest>(request => request.Key["SK"].S == DynamoDbOutboxSchema.LeaseSortKey(5)),
            Arg.Any<CancellationToken>());
        await client.Received(7).UpdateItemAsync(
            Arg.Is<UpdateItemRequest>(request => request.ConditionExpression == KeepCondition),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Release_RepeatsForAStragglerThatTakesABucketBack_AndStillGivesUpInTheEnd()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        // Every read names the relay again, as a cancelled round's claim landing after each
        // pass would. The release must not spin for a stopping host.
        ReturnCoordination(client, [.. Leases("relay-a", 0, 1)]);
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        await store.ReleaseBucketLeasesAsync(s_request, previousBuckets: [0, 1]);

        await client.Received(3).QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>());
        await client.Received(6).UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>());
        // The stopped record is written once, not once per pass.
        await client.Received(1).PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Heartbeat_OnlyMovesForward_AndARefusedOneDoesNotFailTheRound()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        ReturnCoordination(client, [.. Leases("relay-a", 0, 7), Relay("relay-a")]);
        client.PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>())
            .Returns<PutItemResponse>(_ => throw new ConditionalCheckFailedException("The conditional request failed"));
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        // A stopped relay's tombstone refuses this heartbeat. The round carries on: the
        // leases this relay still holds are renewed, and its peers keep the later record.
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(s_request);

        await Assert.That(string.Join(',', owned)).IsEqualTo("0,1,2,3,4,5,6,7");
        await client.Received(1).PutItemAsync(
            Arg.Is<PutItemRequest>(request =>
                request.ConditionExpression == "attribute_not_exists(#lastSeen) OR #lastSeen <= :now"
                && request.ExpressionAttributeValues[":now"].N == s_nowTicks),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RefusedHeartbeat_ClaimsNothing_AndStillKeepsWhatItHolds()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        // Buckets 4-7 are free. The refused heartbeat says this host's clock is behind a
        // timestamp written for its relay id, so a lease claimed now would expire early on a
        // peer's clock while this relay counted a whole lease duration.
        ReturnCoordination(client, [.. Leases("relay-a", 0, 3), Relay("relay-a")]);
        client.PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>())
            .Returns<PutItemResponse>(_ => throw new ConditionalCheckFailedException("The conditional request failed"));
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(s_request);

        await Assert.That(string.Join(',', owned)).IsEqualTo("0,1,2,3");
        await client.Received(4).UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>());
        await client.Received(4).UpdateItemAsync(
            Arg.Is<UpdateItemRequest>(request => request.ConditionExpression == KeepCondition),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(0)]
    [Arguments(-60)]
    public async Task StoppedRecord_IsStampedLaterThanEveryHeartbeatThisStoreSent(int clockStepSeconds)
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var writes = new List<PutItemRequest>();
        ReturnCoordination(client, [.. Leases("relay-a", 0, 7), Relay("relay-a")]);
        client.PutItemAsync(Arg.Any<PutItemRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            writes.Add(call.Arg<PutItemRequest>());
            return new PutItemResponse();
        });
        var clock = new SteppedClock();
        var store = new DynamoDbOutboxStore(client, s_options, clock);
        await store.AcquireBucketLeasesAsync(s_request);

        // The stop lands in the tick of the round it cancels, or after the clock was set back.
        // Either way that round's heartbeat, still on its way, passes "#lastSeen <= :now"
        // against a record stamped with the clock, and replaces it without the stopped mark.
        clock.Step(TimeSpan.FromSeconds(clockStepSeconds));
        await store.ReleaseBucketLeasesAsync(s_request, previousBuckets: []);

        long heartbeat = long.Parse(writes[0].Item["LastSeenUtc"].N, CultureInfo.InvariantCulture);
        long stopped = long.Parse(writes[1].Item["LastSeenUtc"].N, CultureInfo.InvariantCulture);
        await Assert.That(writes[1].Item.ContainsKey("StoppedAtUtc")).IsTrue();
        await Assert.That(stopped).IsEqualTo(heartbeat + 1);
    }

    [Test]
    public async Task Fetch_IsStronglyConsistent_AndThePendingProbeIsACheapOneKeyRead()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(new QueryResponse());
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        // The AWS SDK leaves the collections of an empty response null.
        await Assert.That(await store.GetNextBatchAsync(3, 500)).IsEmpty();
        await Assert.That(await store.GetBucketsWithPendingAsync([3])).IsEmpty();

        await client.Received(1).QueryAsync(
            Arg.Is<QueryRequest>(request => request.ConsistentRead == true && request.Limit == 500
                && request.ExpressionAttributeValues[":pk"].S == "OUTBOX#MESSAGES#3"),
            Arg.Any<CancellationToken>());
        await client.Received(1).QueryAsync(
            Arg.Is<QueryRequest>(request => request.ConsistentRead != true && request.Limit == 1
                && request.ProjectionExpression == "#projected"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task PendingMetrics_CountASmallBacklogWithTheHeadRead_InOneQueryPerBucket()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            QueryRequest request = call.Arg<QueryRequest>();
            lock (queries)
            {
                queries.Add(request);
            }

            return request.ExpressionAttributeValues[":pk"].S == "OUTBOX#MESSAGES#4"
                ? new QueryResponse { Items = [Message(1), Message(2), Message(3)], Count = 3 }
                : new QueryResponse();
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        OutboxPendingMetrics? sample = await store.GetPendingMetricsAsync();

        await Assert.That(sample!.PendingCount).IsEqualTo(3);
        await Assert.That(sample.OldestCreatedAtUtc).IsEqualTo(s_now);
        // One query per bucket, projecting only the timestamp: no separate count query.
        await Assert.That(queries.Count).IsEqualTo(8);
        await Assert.That(queries.All(query => query.Select is null && query.Limit == 100
            && query.ExclusiveStartKey is null && query.ProjectionExpression == "#projected"
            && query.ExpressionAttributeNames["#projected"] == "CreatedAtUtc")).IsTrue();
    }

    [Test]
    public async Task PendingMetrics_ResumeCountingAfterTheHeadPage_AndStopAtTheLimit()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var options = new DynamoDbOutboxOptions { TableName = "outbox", BucketCount = 1, PendingCountLimit = 250 };
        var queries = new List<QueryRequest>();
        Dictionary<string, AttributeValue> headPageEnd = PageEnd("head-page-end");
        Dictionary<string, AttributeValue> countPageEnd = PageEnd("count-page-end");
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Gap probes run concurrently: record and number each call under the lock.
            int callNumber;
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
                callNumber = queries.Count;
            }

            return callNumber switch
            {
                1 => new QueryResponse
                {
                    Items = [.. Enumerable.Range(1, 100).Select(sequence => Message(sequence))],
                    Count = 100,
                    LastEvaluatedKey = headPageEnd
                },
                2 => new QueryResponse { Count = 60, LastEvaluatedKey = countPageEnd },
                _ => new QueryResponse { Count = 90, LastEvaluatedKey = countPageEnd }
            };
        });
        var store = new DynamoDbOutboxStore(client, options, new FixedClock());

        OutboxPendingMetrics? sample = await store.GetPendingMetricsAsync();

        await Assert.That(sample!.PendingCount).IsEqualTo(250);
        await Assert.That(queries.Count).IsEqualTo(3);
        // The count starts after the rows the head page already counted, so none is read twice.
        await Assert.That(queries[1].Select).IsEqualTo(Select.COUNT);
        await Assert.That(queries[1].ExclusiveStartKey).IsSameReferenceAs(headPageEnd);
        await Assert.That(queries[1].Limit).IsEqualTo(150);
        await Assert.That(queries[2].ExclusiveStartKey).IsSameReferenceAs(countPageEnd);
        await Assert.That(queries[2].Limit).IsEqualTo(90);
    }

    [Test]
    public async Task PendingMetrics_ReadNoFurther_WhenTheHeadPageReachesTheLimit()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var options = new DynamoDbOutboxOptions { TableName = "outbox", BucketCount = 1, PendingCountLimit = 2 };
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(new QueryResponse
        {
            Items = [Message(1), Message(2)],
            Count = 2,
            LastEvaluatedKey = PageEnd("more")
        });
        var store = new DynamoDbOutboxStore(client, options, new FixedClock());

        OutboxPendingMetrics? sample = await store.GetPendingMetricsAsync();

        await Assert.That(sample!.PendingCount).IsEqualTo(2);
        await client.Received(1).QueryAsync(
            Arg.Is<QueryRequest>(request => request.Limit == 2), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task LeaseWithoutAnExpiry_IsFree_NotStuckWithWhoeverItNames()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        Dictionary<string, AttributeValue> foreign = Leases("relay-gone", 2, 2).Single();
        foreign.Remove("ExpiresAtUtc");
        ReturnCoordination(client, [foreign]);
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(s_request);

        // No comparison can match a missing expiry, so the claim names that case itself.
        await Assert.That(string.Join(',', owned)).IsEqualTo("0,1,2,3,4,5,6,7");
    }

    [Test]
    public async Task Fetch_ReadsAgain_WhenAMessageCommittedIntoAGapBehindTheQuery()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Gap probes run concurrently: record and number each call under the lock.
            int callNumber;
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
                callNumber = queries.Count;
            }

            return callNumber switch
            {
                // A transaction wrote 2 and 3. The first read passed position 2 before the
                // commit and still returned 3: a query is only read-committed.
                1 => new QueryResponse { Items = [Message(1), Message(3)] },
                // The probe of the gap finds message 2.
                2 => new QueryResponse { Count = 1 },
                _ => new QueryResponse { Items = [Message(1), Message(2), Message(3)] }
            };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(4, 100);

        await Assert.That(string.Join(',', batch.Select(message => message.Id))).IsEqualTo("1,2,3");
        await Assert.That(queries.Count).IsEqualTo(3);
        await Assert.That(queries[1].Select).IsEqualTo(Select.COUNT);
        await Assert.That(queries[1].Limit).IsEqualTo(1);
        await Assert.That(queries[1].ConsistentRead == true).IsTrue();
        await Assert.That(queries[1].ExpressionAttributeValues[":first"].S).IsEqualTo("0000000000000000002");
        await Assert.That(queries[1].ExpressionAttributeValues[":last"].S).IsEqualTo("0000000000000000002");
    }

    [Test]
    public async Task FirstFetchOfABucket_ProbesEverythingBelowItsHead_BecauseAHandoverLeavesNoBaseline()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Gap probes run concurrently: record and number each call under the lock.
            int callNumber;
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
                callNumber = queries.Count;
            }

            return callNumber switch
            {
                // This store has just taken the bucket over. Its peer published up to 9; a
                // transaction wrote 10 and 11, and the query returned only 11.
                1 => new QueryResponse { Items = [Message(11)] },
                2 => new QueryResponse { Count = 1 },
                3 => new QueryResponse { Items = [Message(10), Message(11)] },
                // The second read is checked too, and nothing committed in front of 10.
                4 => new QueryResponse { Count = 0 },
                // Once the first batch is marked, the bucket has a baseline again.
                5 => new QueryResponse { Items = [Message(12)] },
                _ => throw new InvalidOperationException("A contiguous batch needs no probe.")
            };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        client.BatchWriteItemAsync(Arg.Any<BatchWriteItemRequest>(), Arg.Any<CancellationToken>())
            .Returns(new BatchWriteItemResponse());

        IReadOnlyList<OutboxMessage> first = await store.GetNextBatchAsync(4, 100);
        await store.MarkPublishedAsync(4, first);
        IReadOnlyList<OutboxMessage> second = await store.GetNextBatchAsync(4, 100);

        await Assert.That(string.Join(',', first.Select(message => message.Id))).IsEqualTo("10,11");
        await Assert.That(queries[1].ExpressionAttributeValues[":first"].S).IsEqualTo("0000000000000000001");
        await Assert.That(queries[1].ExpressionAttributeValues[":last"].S).IsEqualTo("0000000000000000010");
        await Assert.That(queries[3].ExpressionAttributeValues[":last"].S).IsEqualTo("0000000000000000009");
        await Assert.That(string.Join(',', second.Select(message => message.Id))).IsEqualTo("12");
        await Assert.That(queries.Count).IsEqualTo(5);
    }

    [Test]
    public async Task Fetch_KeepsABatch_WhoseGapsStayEmpty_AndProbesTheGapBehindThePreviousBatch()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Gap probes run concurrently: record and number each call under the lock.
            int callNumber;
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
                callNumber = queries.Count;
            }

            return callNumber switch
            {
                1 => new QueryResponse { Items = [Message(1), Message(2)] },
                // Sequence 3 was reserved by a transaction that never committed.
                2 => new QueryResponse { Items = [Message(4), Message(5)] },
                _ => new QueryResponse { Count = 0 }
            };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        client.BatchWriteItemAsync(Arg.Any<BatchWriteItemRequest>(), Arg.Any<CancellationToken>())
            .Returns(new BatchWriteItemResponse());

        await store.MarkPublishedAsync(4, await store.GetNextBatchAsync(4, 100));
        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(4, 100);

        // One minimal probe for the abandoned number, and no second fetch.
        await Assert.That(string.Join(',', batch.Select(message => message.Id))).IsEqualTo("4,5");
        await Assert.That(queries.Count).IsEqualTo(3);
        await Assert.That(queries[2].ExpressionAttributeValues[":first"].S).IsEqualTo("0000000000000000003");
    }

    [Test]
    public async Task RefetchOfAnUnmarkedBatch_ProbesItsGapsAgain_BecauseATransactionCanCommitIntoThemLater()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Gap probes run concurrently: record and number each call under the lock.
            int callNumber;
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
                callNumber = queries.Count;
            }

            return callNumber switch
            {
                // Sequence 2 is reserved by a transaction that has not committed yet.
                1 => new QueryResponse { Items = [Message(1), Message(3)] },
                2 => new QueryResponse { Count = 0 },
                // The publish failed, so nothing was marked and the batch is read again. The
                // transaction commits 2 and 4 meanwhile; the read had passed position 2.
                3 => new QueryResponse { Items = [Message(1), Message(3), Message(4)] },
                4 => new QueryResponse { Count = 1 },
                _ => new QueryResponse { Items = [Message(1), Message(2), Message(3), Message(4)] }
            };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        await store.GetNextBatchAsync(4, 100);
        IReadOnlyList<OutboxMessage> refetched = await store.GetNextBatchAsync(4, 100);

        // A baseline taken from the first read would sit past the gap and hide it: 4 would
        // be published ahead of 2, out of the order their transaction wrote them in.
        await Assert.That(string.Join(',', refetched.Select(message => message.Id))).IsEqualTo("1,2,3,4");
        await Assert.That(queries[3].Select).IsEqualTo(Select.COUNT);
        await Assert.That(queries[3].ExpressionAttributeValues[":first"].S).IsEqualTo("0000000000000000002");
    }

    [Test]
    public async Task Fetch_BoundsItsProbes_WhenManyWritersLeaveManyGaps()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        int probes = 0;
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (call.Arg<QueryRequest>().Select != Select.COUNT)
            {
                return new QueryResponse { Items = [.. Enumerable.Range(0, 40).Select(index => Message(1 + (index * 2)))] };
            }

            Interlocked.Increment(ref probes);
            return new QueryResponse { Count = 0 };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(4, 100);

        // The rows behind the ninth gap wait for the next fetch, which probes from there.
        await Assert.That(batch.Count).IsEqualTo(9);
        await Assert.That(batch[^1].Id).IsEqualTo(17);
        await Assert.That(probes).IsEqualTo(8);
    }

    [Test]
    public async Task Fetch_StopsAtTheNinthGap_BecauseAnUnprobedGapCanHoldALateArrival()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Gap probes run concurrently: record and number each call under the lock.
            int callNumber;
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
                callNumber = queries.Count;
            }

            return callNumber switch
            {
                // Abandoned reservations left 1, 3, ..., 15 empty. A transaction wrote 17 and
                // 18; the query passed position 17 before the commit and still returned 18.
                1 => new QueryResponse { Items = [.. Enumerable.Range(1, 9).Select(index => Message(index * 2))] },
                <= 9 => new QueryResponse { Count = 0 },
                _ => throw new InvalidOperationException("The ninth gap is past the probe budget.")
            };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        OutboxBatch batch = await store.GetNextBatchWithContinuationAsync(4, 100);

        // 18 is not published ahead of 17: it waits behind the gap no probe has checked. It is
        // still pending, so the relay is told to read again rather than wait for a poll.
        await Assert.That(string.Join(',', batch.Messages.Select(message => message.Id))).IsEqualTo("2,4,6,8,10,12,14,16");
        await Assert.That(batch.HasMore).IsTrue();
        await Assert.That(queries.Count).IsEqualTo(9);
    }

    [Test]
    public async Task Fetch_ChecksTheSecondRead_BecauseAnotherTransactionCanCommitIntoItsGaps()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Gap probes run concurrently: record and number each call under the lock.
            int callNumber;
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
                callNumber = queries.Count;
            }

            return callNumber switch
            {
                // A transaction wrote 2 and 3; the first read returned only 3.
                1 => new QueryResponse { Items = [Message(1), Message(3)] },
                2 => new QueryResponse { Count = 1 },
                // Another transaction wrote 4 and 5 during the second read, which returned 5
                // but not 4.
                3 => new QueryResponse { Items = [Message(1), Message(2), Message(3), Message(5)] },
                4 => new QueryResponse { Count = 1 },
                _ => throw new InvalidOperationException("A second late arrival needs no third read.")
            };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        OutboxBatch batch = await store.GetNextBatchWithContinuationAsync(4, 100);

        await Assert.That(string.Join(',', batch.Messages.Select(message => message.Id))).IsEqualTo("1,2,3");
        await Assert.That(batch.HasMore).IsTrue();
        await Assert.That(queries.Count).IsEqualTo(4);
        await Assert.That(queries[3].ExpressionAttributeValues[":first"].S).IsEqualTo("0000000000000000004");
        await Assert.That(queries[3].ExpressionAttributeValues[":last"].S).IsEqualTo("0000000000000000004");
    }

    [Test]
    public async Task Fetch_ReadsOnePage_AndReportsMore_WhenThePageEndsBeforeTheBucket()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
            }

            // DynamoDB ended the page at 1 MB, three rows into a batch of up to 500.
            return new QueryResponse
            {
                Items = [Message(1), Message(2), Message(3)],
                LastEvaluatedKey = new Dictionary<string, AttributeValue>
                {
                    ["PK"] = new() { S = "OUTBOX#MESSAGES#4" },
                    ["SK"] = new() { S = DynamoDbOutboxSchema.MessageSortKey(3) }
                }
            };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        OutboxBatch batch = await store.GetNextBatchWithContinuationAsync(4, 500);

        // The rows behind the page are left for the next fetch, after this page is published.
        await Assert.That(string.Join(',', batch.Messages.Select(message => message.Id))).IsEqualTo("1,2,3");
        await Assert.That(batch.HasMore).IsTrue();
        await Assert.That(queries.Count).IsEqualTo(1);
        await Assert.That(queries[0].ExclusiveStartKey).IsNull();
    }

    [Test]
    public async Task Fetch_ReportsNothingMore_WhenTheBucketEndsWithinThePage()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResponse { Items = [Message(1), Message(2)] });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        OutboxBatch batch = await store.GetNextBatchWithContinuationAsync(4, 500);

        await Assert.That(batch.Messages.Count).IsEqualTo(2);
        await Assert.That(batch.HasMore).IsFalse();
    }

    [Test]
    public async Task Fetch_ReportsMore_WhenASecondLateArrivalCutsEveryRow()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var queries = new List<QueryRequest>();
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Gap probes run concurrently: record and number each call under the lock.
            int callNumber;
            lock (queries)
            {
                queries.Add(call.Arg<QueryRequest>());
                callNumber = queries.Count;
            }

            return callNumber switch
            {
                // Each read passed a position just before a transaction committed into it.
                1 => new QueryResponse { Items = [Message(2)] },
                2 => new QueryResponse { Count = 1 },
                3 => new QueryResponse { Items = [Message(3)] },
                4 => new QueryResponse { Count = 1 },
                _ => throw new InvalidOperationException("A second late arrival needs no third read.")
            };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        OutboxBatch batch = await store.GetNextBatchWithContinuationAsync(4, 100);

        // Nothing can be returned in order yet, but the bucket is not empty.
        await Assert.That(batch.Messages).IsEmpty();
        await Assert.That(batch.HasMore).IsTrue();
    }

    [Test]
    public async Task Fetch_ProbesItsGapsConcurrently_AndCutsAtTheEarliestLateArrival()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        int reads = 0;
        int probes = 0;
        var firstProbesInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            QueryRequest request = call.Arg<QueryRequest>();
            if (request.Select != Select.COUNT)
            {
                // Both reads leave four gaps: in front of 2, 4, 6 and 8.
                Interlocked.Increment(ref reads);
                return new QueryResponse { Items = [Message(2), Message(4), Message(6), Message(8)] };
            }

            // No probe of the first read answers until all four are in flight; probes sent
            // one after another would never get there.
            if (Interlocked.Increment(ref probes) == 4)
            {
                firstProbesInFlight.SetResult();
            }

            await firstProbesInFlight.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // Transactions keep committing into the gaps at 3 and 5; the one at 3 decides.
            string first = request.ExpressionAttributeValues[":first"].S;
            bool found = first == DynamoDbOutboxSchema.MessageSortKey(3) || first == DynamoDbOutboxSchema.MessageSortKey(5);
            return new QueryResponse { Count = found ? 1 : 0 };
        });
        var store = new DynamoDbOutboxStore(client, s_options, new FixedClock());

        OutboxBatch batch = await store.GetNextBatchWithContinuationAsync(4, 100);

        await Assert.That(string.Join(',', batch.Messages.Select(message => message.Id))).IsEqualTo("2");
        await Assert.That(batch.HasMore).IsTrue();
        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(probes).IsEqualTo(8);
    }

    [Test]
    public async Task MarkPublished_RetriesOnlyWhatDynamoDbLeftUnprocessed()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var requests = new List<List<string>>();
        client.BatchWriteItemAsync(Arg.Any<BatchWriteItemRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            List<WriteRequest> deletes = call.Arg<BatchWriteItemRequest>().RequestItems["outbox"];
            requests.Add([.. deletes.Select(delete => delete.DeleteRequest.Key["SK"].S)]);
            // Throttled once: the last two deletes of the first request come back.
            return requests.Count == 1
                ? new BatchWriteItemResponse
                {
                    UnprocessedItems = new Dictionary<string, List<WriteRequest>> { ["outbox"] = deletes[^2..] }
                }
                : new BatchWriteItemResponse();
        });
        var store = new DynamoDbOutboxStore(client, s_options, new ImmediateTimers());

        await store.MarkPublishedAsync(4, [.. Enumerable.Range(1, 30).Select(Published)]);

        await Assert.That(requests.Count).IsEqualTo(3);
        await Assert.That(requests[0].Count).IsEqualTo(25);
        await Assert.That(string.Join(',', requests[1])).IsEqualTo("0000000000000000024,0000000000000000025");
        await Assert.That(requests[2].Count).IsEqualTo(5);
    }

    [Test]
    public async Task MarkPublished_Fails_WhenThrottlingOutlastsItsRetries()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        client.BatchWriteItemAsync(Arg.Any<BatchWriteItemRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            new BatchWriteItemResponse
            {
                UnprocessedItems = new Dictionary<string, List<WriteRequest>>
                {
                    ["outbox"] = call.Arg<BatchWriteItemRequest>().RequestItems["outbox"]
                }
            });
        var store = new DynamoDbOutboxStore(client, s_options, new ImmediateTimers());

        // The relay treats this as a failed cycle: the rows stay and are published again.
        await Assert.That(async () => await store.MarkPublishedAsync(0, [Published(1)]))
            .Throws<InvalidOperationException>();
        await client.Received(8).BatchWriteItemAsync(Arg.Any<BatchWriteItemRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task MarkPublished_OfNothing_MakesNoRequest()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        var store = new DynamoDbOutboxStore(client, s_options);

        await store.MarkPublishedAsync(0, []);

        await Assert.That(client.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task DeadHeartbeat_IsPrunedByTheLowestRankedRelay_NotByEveryRelay()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        ReturnCoordination(client, [.. Leases("relay-a", 0, 3), .. Leases("relay-b", 4, 7),
            Relay("relay-a"), Relay("relay-b"), DeadRelay("relay-dead")]);
        var follower = new DynamoDbOutboxStore(client, s_options, new FixedClock());
        OutboxLeaseRequest followerRequest = new()
        {
            RelayId = "relay-b",
            BucketCount = s_request.BucketCount,
            LeaseDuration = s_request.LeaseDuration
        };

        // Each delete costs a write on the coordination partition, even of a record a peer
        // already deleted: a fleet that all pruned at the same cadence would stampede it.
        for (int round = 0; round < 10; round++)
        {
            await follower.AcquireBucketLeasesAsync(followerRequest);
        }

        await client.DidNotReceive().DeleteItemAsync(Arg.Any<DeleteItemRequest>(), Arg.Any<CancellationToken>());

        var lowest = new DynamoDbOutboxStore(client, s_options, new FixedClock());
        for (int round = 0; round < 10; round++)
        {
            await lowest.AcquireBucketLeasesAsync(s_request);
        }

        await client.Received(1).DeleteItemAsync(
            Arg.Is<DeleteItemRequest>(request => request.Key["SK"].S == DynamoDbOutboxSchema.RelaySortKey("relay-dead")),
            Arg.Any<CancellationToken>());
        await client.Received(1).DeleteItemAsync(Arg.Any<DeleteItemRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeadHeartbeat_IsStillPrunedByAFollower_AtTheSlowerCadence()
    {
        IAmazonDynamoDB client = Substitute.For<IAmazonDynamoDB>();
        ReturnCoordination(client, [.. Leases("relay-a", 0, 3), .. Leases("relay-b", 4, 7),
            Relay("relay-a"), Relay("relay-b"), DeadRelay("relay-dead")]);
        var follower = new DynamoDbOutboxStore(client, s_options, new FixedClock());
        OutboxLeaseRequest followerRequest = new()
        {
            RelayId = "relay-b",
            BucketCount = s_request.BucketCount,
            LeaseDuration = s_request.LeaseDuration
        };

        // relay-a never prunes here, as a lowest-ranked relay whose deletes keep failing would not.
        for (int round = 0; round < 99; round++)
        {
            await follower.AcquireBucketLeasesAsync(followerRequest);
        }

        await client.DidNotReceive().DeleteItemAsync(Arg.Any<DeleteItemRequest>(), Arg.Any<CancellationToken>());
        await follower.AcquireBucketLeasesAsync(followerRequest);
        await client.Received(1).DeleteItemAsync(Arg.Any<DeleteItemRequest>(), Arg.Any<CancellationToken>());
    }

    private static Dictionary<string, AttributeValue> DeadRelay(string relayId)
    {
        Dictionary<string, AttributeValue> relay = Relay(relayId);
        relay["LastSeenUtc"] = DynamoDbOutboxSchema.Number(s_now.AddMinutes(-10).UtcTicks);
        return relay;
    }

    private static void ReturnCoordination(IAmazonDynamoDB client, List<Dictionary<string, AttributeValue>> items)
    {
        client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResponse { Items = items });
    }

    private static void RefuseLeaseWrites(IAmazonDynamoDB client, int bucket)
    {
        client.UpdateItemAsync(
                Arg.Is<UpdateItemRequest>(request => request.Key["SK"].S == DynamoDbOutboxSchema.LeaseSortKey(bucket)),
                Arg.Any<CancellationToken>())
            .Returns<UpdateItemResponse>(_ => throw new ConditionalCheckFailedException("The conditional request failed"));
    }

    private static IEnumerable<Dictionary<string, AttributeValue>> Leases(string owner, int first, int last)
    {
        return Enumerable.Range(first, last - first + 1).Select(bucket => new Dictionary<string, AttributeValue>
        {
            ["PK"] = new() { S = "OUTBOX#COORDINATION" },
            ["SK"] = new() { S = DynamoDbOutboxSchema.LeaseSortKey(bucket) },
            ["Owner"] = new() { S = owner },
            ["ExpiresAtUtc"] = DynamoDbOutboxSchema.Number(s_now.AddSeconds(20).UtcTicks)
        });
    }

    private static Dictionary<string, AttributeValue> Relay(string relayId)
    {
        return new()
        {
            ["PK"] = new()
            {
                S = "OUTBOX#COORDINATION"
            },
            ["SK"] = new()
            {
                S = DynamoDbOutboxSchema.RelaySortKey(relayId)
            },
            ["LastSeenUtc"] = DynamoDbOutboxSchema.Number(s_now.AddSeconds(-10).UtcTicks)
        };
    }

    private static Dictionary<string, AttributeValue> PageEnd(string sortKey)
    {
        return new()
        {
            ["SK"] = new()
            {
                S = sortKey
            }
        };
    }

    private static Dictionary<string, AttributeValue> Message(long sequence)
    {
        return new()
        {
            ["PK"] = new()
            {
                S = "OUTBOX#MESSAGES#4"
            },
            ["SK"] = new()
            {
                S = DynamoDbOutboxSchema.MessageSortKey(sequence)
            },
            ["MessageId"] = new()
            {
                S = Guid.NewGuid().ToString()
            },
            ["Topic"] = new()
            {
                S = "orders"
            },
            ["CreatedAtUtc"] = DynamoDbOutboxSchema.Number(s_now.UtcTicks),
            ["BucketCount"] = DynamoDbOutboxSchema.Number(8)
        };
    }

    private static OutboxMessage Published(int sequence)
    {
        return new()
        {
            Id = sequence,
            MessageId = Guid.NewGuid(),
            Bucket = 4,
            Topic = "orders",
            CreatedAtUtc = s_now
        };
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return s_now;
        }
    }

    private sealed class SteppedClock : TimeProvider
    {
        private DateTimeOffset _now = s_now;

        public void Step(TimeSpan step)
        {
            _now += step;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return _now;
        }
    }

    /// <summary>Fires every timer at once, so retry backoff costs the test no time.</summary>
    private sealed class ImmediateTimers : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                return true;
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync()
            {
                return ValueTask.CompletedTask;
            }
        }
    }
}
