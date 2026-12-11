using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Dekaf.Outbox;
using Dekaf.Outbox.DynamoDB;

namespace Dekaf.Tests.Integration;

/// <summary>
/// The message side of the DynamoDB outbox against DynamoDB Local: enqueue order, the
/// transactional enqueue, fetch paging, deletion of the published prefix, and the fail-fast
/// checks. Bucket ownership is covered by <see cref="OutboxDynamoDbLeaseTests"/>.
/// </summary>
[Category("MessagingPatterns")]
[ClassDataSource<DynamoDbLocalContainer>(Shared = SharedType.PerTestSession)]
public sealed class OutboxDynamoDbStoreTests(DynamoDbLocalContainer dynamoDb)
{
    [Test]
    public async Task EnqueuedMessage_RoundTripsEveryField()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);
        var message = new OutboxMessage
        {
            MessageId = Guid.NewGuid(),
            Bucket = 3,
            Topic = "orders",
            Key = [1, 2, 3],
            Value = [4, 5],
            Headers = [1, 0],
            Partition = 7,
            CreatedAtUtc = new DateTimeOffset(2026, 9, 1, 8, 30, 0, TimeSpan.Zero)
        };

        await writer.EnqueueAsync(message);
        OutboxMessage read = (await store.GetNextBatchAsync(3, 10)).Single();

        await Assert.That(read.MessageId).IsEqualTo(message.MessageId);
        await Assert.That(read.Bucket).IsEqualTo(3);
        await Assert.That(read.Topic).IsEqualTo("orders");
        await Assert.That(read.Key!.SequenceEqual(message.Key)).IsTrue();
        await Assert.That(read.Value!.SequenceEqual(message.Value)).IsTrue();
        await Assert.That(read.Headers!.SequenceEqual(message.Headers)).IsTrue();
        await Assert.That(read.Partition).IsEqualTo(7);
        await Assert.That(read.CreatedAtUtc).IsEqualTo(message.CreatedAtUtc);
        await Assert.That(read.Id).IsEqualTo(1);
    }

    [Test]
    public async Task NullAndEmptyPayloads_StayDistinct()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);

        // The outbox orders an empty key as a real key; only a null key is keyless. A
        // tombstone is a null value, which an empty value must not turn into.
        await writer.EnqueueAsync(Message(0, key: [], value: []));
        await writer.EnqueueAsync(Message(0, key: null, value: null));
        IReadOnlyList<OutboxMessage> read = await store.GetNextBatchAsync(0, 10);

        await Assert.That(read[0].Key).IsNotNull();
        await Assert.That(read[0].Key!.Length).IsEqualTo(0);
        await Assert.That(read[0].Value).IsNotNull();
        await Assert.That(read[0].Value!.Length).IsEqualTo(0);
        await Assert.That(read[1].Key).IsNull();
        await Assert.That(read[1].Value).IsNull();
        await Assert.That(read[1].Headers).IsNull();
        await Assert.That(read[1].Partition).IsNull();
    }

    [Test]
    public async Task Bucket_ComesBackInEnqueueOrder_AcrossSeparateAndBatchedWrites()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);
        var expected = new List<Guid>();

        for (int index = 0; index < 3; index++)
        {
            expected.Add(await EnqueueOneAsync(writer, bucket: 5));
        }
        // One transaction spanning two buckets: bucket 5 keeps its list order.
        OutboxMessage[] batch = [Message(5), Message(2), Message(5), Message(2), Message(5)];
        await writer.EnqueueAsync(batch);
        expected.AddRange(batch.Where(message => message.Bucket == 5).Select(message => message.MessageId));
        expected.Add(await EnqueueOneAsync(writer, bucket: 5));

        IReadOnlyList<OutboxMessage> read = await store.GetNextBatchAsync(5, 100);

        await Assert.That(read.Select(message => message.MessageId).SequenceEqual(expected)).IsTrue();
        await Assert.That(read.Select(message => message.Id).SequenceEqual(read.Select(message => message.Id).Order())).IsTrue();
        await Assert.That((await store.GetNextBatchAsync(2, 100)).Count).IsEqualTo(2);
    }

    [Test]
    public async Task ConcurrentWriters_NeverOverwriteEachOther()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var store = new DynamoDbOutboxStore(client, options);
        // Separate writers, as separate pods: the counter is the only thing they share.
        DynamoDbOutboxWriter[] writers = Enumerable.Range(0, 4).Select(_ => new DynamoDbOutboxWriter(client, options)).ToArray();

        Guid[] ids = await Task.WhenAll(Enumerable.Range(0, 80).Select(index =>
            Task.Run(() => EnqueueOneAsync(writers[index % writers.Length], bucket: 1))));

        IReadOnlyList<OutboxMessage> read = await store.GetNextBatchAsync(1, 200);
        await Assert.That(read.Count).IsEqualTo(80);
        await Assert.That(read.Select(message => message.MessageId).Order().SequenceEqual(ids.Order())).IsTrue();
        // Concurrent reservations on one writer share counter updates; nothing was cancelled,
        // so the shared slices leave no gaps and never hand out a number twice.
        await Assert.That(read.Select(message => message.Id).Order().SequenceEqual(Enumerable.Range(1, 80).Select(id => (long)id))).IsTrue();
    }

    [Test]
    public async Task OutboxItem_CommitsOrRollsBack_WithTheBusinessWrite()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);

        await client.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = [BusinessPut(options, "order-1"), await writer.CreateTransactWriteItemAsync(Message(4))]
        });
        await Assert.That((await store.GetNextBatchAsync(4, 10)).Count).IsEqualTo(1);

        // The same order again: the business condition fails, so the message must not exist.
        await Assert.That(async () => await client.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = [BusinessPut(options, "order-1"), await writer.CreateTransactWriteItemAsync(Message(4))]
        })).Throws<TransactionCanceledException>();

        await Assert.That((await store.GetNextBatchAsync(4, 10)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task RefusedPut_ReportsTheMessageThatHoldsTheNumber_InsideATransactionToo()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        OutboxMessage[] messages = [Message(2), Message(5)];
        IReadOnlyList<TransactWriteItem> items = await writer.CreateTransactWriteItemsAsync(messages);
        await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = [.. items] });

        // The same puts again under a new token: what a retry looks like once DynamoDB no
        // longer recognises it. The writer tells its own retry from an overwrite by the
        // stored item that each refusal carries, so DynamoDB must really return it.
        TransactionCanceledException? canceled = null;
        try
        {
            await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = [.. items] });
        }
        catch (TransactionCanceledException exception)
        {
            canceled = exception;
        }

        await Assert.That(canceled).IsNotNull();
        await Assert.That(canceled!.CancellationReasons.Count).IsEqualTo(2);
        for (int index = 0; index < messages.Length; index++)
        {
            await Assert.That(canceled.CancellationReasons[index].Code).IsEqualTo("ConditionalCheckFailed");
            await Assert.That(Guid.Parse(canceled.CancellationReasons[index].Item["MessageId"].S))
                .IsEqualTo(messages[index].MessageId);
        }
    }

    [Test]
    public async Task ResetSequenceCounter_FailsTheWrite_InsteadOfOverwritingAPendingMessage()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);
        Guid pending = await EnqueueOneAsync(writer, bucket: 0);

        await client.DeleteItemAsync(options.TableName, new Dictionary<string, AttributeValue>
        {
            ["PK"] = new() { S = "OUTBOX#SEQUENCE#0" },
            ["SK"] = new() { S = "SEQUENCE" }
        });

        await Assert.That(async () => await writer.EnqueueAsync(Message(0))).Throws<ConditionalCheckFailedException>();
        await Assert.That((await store.GetNextBatchAsync(0, 10)).Single().MessageId).IsEqualTo(pending);
    }

    [Test]
    public async Task AbandonedReservations_LeaveGaps_ThatHoldNothingBack()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);

        Guid first = await EnqueueOneAsync(writer, bucket: 3);
        // Reserved for transactions that failed: sequence numbers 2 and 4 never commit.
        await writer.CreateTransactWriteItemAsync(Message(3));
        Guid third = await EnqueueOneAsync(writer, bucket: 3);
        await writer.CreateTransactWriteItemAsync(Message(3));
        Guid fifth = await EnqueueOneAsync(writer, bucket: 3);

        // The store probes each gap for a message that committed behind its query. These
        // gaps stay empty, so the batch comes back whole, and a gap at the head of the next
        // fetch is no obstacle either.
        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(3, 2);
        await Assert.That(batch.Select(message => message.MessageId).SequenceEqual([first, third])).IsTrue();
        await store.MarkPublishedAsync(3, batch);

        IReadOnlyList<OutboxMessage> rest = await store.GetNextBatchAsync(3, 10);
        await Assert.That(rest.Single().MessageId).IsEqualTo(fifth);
        await Assert.That(rest.Single().Id).IsEqualTo(5);
    }

    [Test]
    public async Task StoreThatTakesABucketOver_FetchesFromADrainedBucketsHead()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var previousOwner = new DynamoDbOutboxStore(client, options);
        for (int index = 0; index < 3; index++)
        {
            await EnqueueOneAsync(writer, bucket: 6);
        }

        await previousOwner.MarkPublishedAsync(6, await previousOwner.GetNextBatchAsync(6, 10));
        Guid fourth = await EnqueueOneAsync(writer, bucket: 6);
        Guid fifth = await EnqueueOneAsync(writer, bucket: 6);

        // A new owner knows no previous batch, so it probes everything below the head for a
        // message that committed behind its query. Here that range was published and deleted
        // long ago: the probe finds nothing and the batch stands.
        var newOwner = new DynamoDbOutboxStore(client, options);
        IReadOnlyList<OutboxMessage> batch = await newOwner.GetNextBatchAsync(6, 10);

        await Assert.That(batch.Select(message => message.MessageId).SequenceEqual([fourth, fifth])).IsTrue();
        await Assert.That(batch[0].Id).IsEqualTo(4);
    }

    [Test]
    public async Task MarkPublished_DeletesOnlyThePublishedPrefix_AcrossBatchWriteChunks()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);
        await writer.EnqueueAsync(Enumerable.Range(0, 70).Select(_ => Message(6)).ToArray());
        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(6, 70);

        // 60 rows need three BatchWriteItem requests of at most 25.
        await store.MarkPublishedAsync(6, [.. batch.Take(60)]);

        IReadOnlyList<OutboxMessage> remaining = await store.GetNextBatchAsync(6, 70);
        await Assert.That(remaining.Select(message => message.MessageId)
            .SequenceEqual(batch.Skip(60).Select(message => message.MessageId))).IsTrue();
    }

    [Test]
    public async Task GetNextBatch_HonoursMaxCount_AndStopsAtTheOneMegabytePage()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);
        byte[] value = new byte[300 * 1024];
        var enqueued = new List<Guid>();
        for (int index = 0; index < 6; index++)
        {
            OutboxMessage message = Message(1, value: value);
            enqueued.Add(message.MessageId);
            await writer.EnqueueAsync(message);
        }

        OutboxBatch limited = await store.GetNextBatchWithContinuationAsync(1, 2);
        await Assert.That(limited.Messages.Count).IsEqualTo(2);
        await Assert.That(limited.HasMore).IsTrue();

        // Six 300 KB rows cannot fit one 1 MB query page: a fetch returns one page and says
        // more is pending, and fetching after each mark drains the bucket in order.
        OutboxBatch page = await store.GetNextBatchWithContinuationAsync(1, 50);
        await Assert.That(page.Messages.Count).IsLessThan(6);
        await Assert.That(page.HasMore).IsTrue();

        var drained = new List<Guid>();
        int fetches = 0;
        while (page.Messages.Count > 0)
        {
            drained.AddRange(page.Messages.Select(message => message.MessageId));
            await store.MarkPublishedAsync(1, page.Messages);
            page = await store.GetNextBatchWithContinuationAsync(1, 50);
            fetches++;
        }

        await Assert.That(page.HasMore).IsFalse();
        await Assert.That(fetches).IsGreaterThan(1);
        await Assert.That(drained.SequenceEqual(enqueued)).IsTrue();
    }

    [Test]
    public async Task PendingProbe_ReportsOnlyBucketsWithMessages_InAscendingOrder()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);
        await writer.EnqueueAsync([Message(6), Message(1), Message(6)]);

        await Assert.That(string.Join(',', await store.GetBucketsWithPendingAsync([7, 6, 3, 1, 0]))).IsEqualTo("1,6");
        await Assert.That(await store.GetBucketsWithPendingAsync([0, 2])).IsEmpty();
        await Assert.That(await store.GetBucketsWithPendingAsync([])).IsEmpty();
    }

    [Test]
    public async Task PendingMetrics_CountTheBacklog_AndReportTheOldestBucketHead()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);
        OutboxPendingMetrics? empty = await store.GetPendingMetricsAsync();
        await Assert.That(empty!.PendingCount).IsEqualTo(0);
        await Assert.That(empty.OldestCreatedAtUtc).IsNull();

        var oldest = new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
        await writer.EnqueueAsync(Message(2, createdAt: oldest.AddHours(1)));
        await writer.EnqueueAsync(Message(5, createdAt: oldest));
        await writer.EnqueueAsync(Message(5, createdAt: oldest.AddHours(2)));

        OutboxPendingMetrics? sample = await store.GetPendingMetricsAsync();
        await Assert.That(sample!.PendingCount).IsEqualTo(3);
        await Assert.That(sample.OldestCreatedAtUtc).IsEqualTo(oldest);
    }

    [Test]
    public async Task PendingMetrics_StopCountingABucketAtTheLimit()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions table = await DynamoDbLocalContainer.CreateTableAsync(client);
        var options = new DynamoDbOutboxOptions { TableName = table.TableName, PendingCountLimit = 10 };
        var writer = new DynamoDbOutboxWriter(client, options);
        var store = new DynamoDbOutboxStore(client, options);
        await writer.EnqueueAsync(Enumerable.Range(0, 25).Select(_ => Message(0)).ToArray());
        await writer.EnqueueAsync(Enumerable.Range(0, 4).Select(_ => Message(1)).ToArray());

        OutboxPendingMetrics? sample = await store.GetPendingMetricsAsync();

        await Assert.That(sample!.PendingCount).IsEqualTo(14);
    }

    [Test]
    public async Task MessageFromAWriterWithAnotherBucketCount_FaultsTheRelay()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions table = await DynamoDbLocalContainer.CreateTableAsync(client);
        var misconfigured = new DynamoDbOutboxOptions { TableName = table.TableName, BucketCount = 16 };
        await new DynamoDbOutboxWriter(client, misconfigured).EnqueueAsync(Message(3));
        var store = new DynamoDbOutboxStore(client, table);

        await Assert.That(async () => await store.GetNextBatchAsync(3, 10)).Throws<OutboxMisconfigurationException>();
    }

    [Test]
    public async Task Writer_RejectsAMessageOutsideItsBucketRange_BeforeAnyRequest()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        DynamoDbOutboxOptions options = await DynamoDbLocalContainer.CreateTableAsync(client);
        var writer = new DynamoDbOutboxWriter(client, options);

        await Assert.That(async () => await writer.EnqueueAsync(Message(8))).Throws<ArgumentException>();
        await Assert.That(async () => await writer.EnqueueAsync(
            Enumerable.Range(0, DynamoDbOutboxWriter.MaxTransactionItems + 1).Select(_ => Message(0)).ToArray()))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task TwoOutboxes_ShareATableWithCustomKeyNames_WithoutSeeingEachOther()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        var orders = new DynamoDbOutboxOptions
        {
            TableName = $"shared-{Guid.NewGuid():N}",
            PartitionKeyAttributeName = "pk",
            SortKeyAttributeName = "sk",
            KeyPrefix = "ORDERS"
        };
        var billing = new DynamoDbOutboxOptions
        {
            TableName = orders.TableName,
            PartitionKeyAttributeName = "pk",
            SortKeyAttributeName = "sk",
            KeyPrefix = "BILLING"
        };
        await DynamoDbOutboxTable.CreateIfNotExistsAsync(client, orders);
        await DynamoDbOutboxTable.CreateIfNotExistsAsync(client, billing);
        await new DynamoDbOutboxWriter(client, orders).EnqueueAsync(Message(0));
        var ordersStore = new DynamoDbOutboxStore(client, orders);
        var billingStore = new DynamoDbOutboxStore(client, billing);
        var request = new OutboxLeaseRequest { RelayId = "relay", BucketCount = 8, LeaseDuration = TimeSpan.FromSeconds(30) };

        // Same relay id, same table: each outbox still leases its own eight buckets.
        await Assert.That((await ordersStore.AcquireBucketLeasesAsync(request)).Count).IsEqualTo(8);
        await Assert.That((await billingStore.AcquireBucketLeasesAsync(request)).Count).IsEqualTo(8);
        await Assert.That((await ordersStore.GetNextBatchAsync(0, 10)).Count).IsEqualTo(1);
        await Assert.That(await billingStore.GetNextBatchAsync(0, 10)).IsEmpty();
    }

    [Test]
    [Arguments("id", "SK", "S")]
    [Arguments("PK", "sort", "S")]
    [Arguments("PK", "SK", "N")]
    public async Task ExistingTableWithAnotherKeySchema_FailsSetup_InsteadOfEveryLaterRequest(
        string partitionKey, string sortKey, string sortKeyType)
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        var options = new DynamoDbOutboxOptions { TableName = $"foreign-{Guid.NewGuid():N}" };
        await client.CreateTableAsync(new CreateTableRequest
        {
            TableName = options.TableName,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions =
            [
                new AttributeDefinition(partitionKey, ScalarAttributeType.S),
                new AttributeDefinition(sortKey, sortKeyType)
            ],
            KeySchema = [new KeySchemaElement(partitionKey, KeyType.HASH), new KeySchemaElement(sortKey, KeyType.RANGE)]
        });

        await Assert.That(async () => await DynamoDbOutboxTable.CreateIfNotExistsAsync(client, options))
            .Throws<OutboxMisconfigurationException>()
            .WithMessageContaining(options.TableName);
    }

    [Test]
    public async Task ExistingTableWithTheConfiguredKeyNames_PassesSetup()
    {
        using AmazonDynamoDBClient client = dynamoDb.CreateClient();
        var options = new DynamoDbOutboxOptions
        {
            TableName = $"named-{Guid.NewGuid():N}",
            PartitionKeyAttributeName = "pk",
            SortKeyAttributeName = "sk"
        };

        // Twice: the second call finds the table it made and must accept it.
        await DynamoDbOutboxTable.CreateIfNotExistsAsync(client, options);
        await DynamoDbOutboxTable.CreateIfNotExistsAsync(client, options);

        await new DynamoDbOutboxWriter(client, options).EnqueueAsync(Message(1));
        await Assert.That((await new DynamoDbOutboxStore(client, options).GetNextBatchAsync(1, 10)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task DynamoDbLocal_KeepsIdleConnectionsOpenLongerThanTheClientPoolsThem(
        CancellationToken cancellationToken)
    {
        // The clients drop pooled connections before the server closes them, so no write is
        // sent on a connection the server is closing (#4893). Pin the server side of that: a
        // connection idle for twice the client's limit must still serve the next request.
        var serviceUrl = new Uri(dynamoDb.ServiceUrl);
        using var connection = new TcpClient();
        await connection.ConnectAsync(serviceUrl.Host, serviceUrl.Port, cancellationToken);
        NetworkStream stream = connection.GetStream();

        await Assert.That(await SendUnsignedGetAsync(stream, cancellationToken)).StartsWith("HTTP/1.1 400");
        await Task.Delay(DynamoDbLocalContainer.PooledConnectionIdleTimeout * 2, cancellationToken);

        await Assert.That(await SendUnsignedGetAsync(stream, cancellationToken)).StartsWith("HTTP/1.1 400");
    }

    // Sends the request the container's readiness check uses and reads one whole response, so
    // the connection is idle afterwards. Returns the status line, or "" if the server closed it.
    private static async Task<string> SendUnsignedGetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        await stream.WriteAsync("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray(), cancellationToken);
        var received = new List<byte>();
        byte[] buffer = new byte[4096];
        int headerEnd;
        while ((headerEnd = IndexOfHeaderEnd(received)) < 0)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return string.Empty;
            }

            received.AddRange(buffer.AsSpan(0, read));
        }

        string headers = Encoding.ASCII.GetString(received.ToArray(), 0, headerEnd);
        Match contentLength = Regex.Match(headers, @"(?im)^Content-Length:\s*(\d+)");
        int remaining = int.Parse(contentLength.Groups[1].Value, CultureInfo.InvariantCulture) -
            (received.Count - headerEnd - 4);
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read == 0)
            {
                return string.Empty;
            }

            remaining -= read;
        }

        return headers[..headers.IndexOf('\r')];
    }

    private static int IndexOfHeaderEnd(List<byte> received)
    {
        return CollectionsMarshal.AsSpan(received).IndexOf("\r\n\r\n"u8);
    }

    private static OutboxMessage Message(
        int bucket, byte[]? key = null, byte[]? value = null, DateTimeOffset? createdAt = null)
    {
        return new()
        {
            MessageId = Guid.NewGuid(),
            Bucket = bucket,
            Topic = "orders",
            Key = key,
            Value = value,
            CreatedAtUtc = createdAt ?? DateTimeOffset.UtcNow
        };
    }

    private static async Task<Guid> EnqueueOneAsync(IDynamoDbOutboxWriter writer, int bucket)
    {
        OutboxMessage message = Message(bucket);
        await writer.EnqueueAsync(message);
        return message.MessageId;
    }

    private static TransactWriteItem BusinessPut(DynamoDbOutboxOptions options, string orderId)
    {
        return new()
        {
            Put = new Put
            {
                TableName = options.TableName,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["PK"] = new() { S = "ORDER#" + orderId },
                    ["SK"] = new() { S = "ORDER" }
                },
                ConditionExpression = "attribute_not_exists(PK)"
            }
        };
    }
}
