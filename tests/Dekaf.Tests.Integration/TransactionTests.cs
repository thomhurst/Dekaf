using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for producer transactions.
/// </summary>
[Category("Transaction")]
public class TransactionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task InitTransactions_SetsProducerIdAndEpoch()
    {
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-init-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .BuildAsync();

        // Should not throw
        await producer.InitTransactionsAsync();
    }

    [Test]
    [Timeout(60_000)]
    public async Task Transaction_ProduceThenCommit_InlineContinuationDoesNotDeadlock(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-commit-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.InitTransactionsAsync(cancellationToken);

        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            // Produce resumes inline on the sender thread. Commit must yield at the
            // asynchronous flush boundary so the sender can finish batch cleanup.
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "txn-key",
                Value = "txn-value"
            }, cancellationToken);

            await txn.CommitAsync(cancellationToken);
        }

        // Consume the message - it should be visible after commit
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync(cancellationToken);

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Value).IsEqualTo("txn-value");
    }

    /// <summary>
    /// A transactional producer refuses a produce outside an open transaction (#3748): before
    /// InitTransactionsAsync it would be a plain non-idempotent write, and after a commit the
    /// broker would open a transaction the producer does not track, which the next commit would
    /// silently include. Only the records produced inside each transaction reach the topic.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task Produce_OutsideOpenTransaction_IsRefusedAndNeverReachesTheTopic(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-outside-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        TransactionException? beforeInit = await Assert.That(
                () => producer.ProduceAsync(topic, "stray", "before-init", cancellationToken).AsTask())
            .Throws<TransactionException>();
        await Assert.That(beforeInit!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);

        await producer.InitTransactionsAsync(cancellationToken);

        await using (ITransaction<string, string> first = producer.BeginTransaction())
        {
            await first.ProduceAsync(topic, "key", "first", cancellationToken);
            await first.CommitAsync(cancellationToken);
        }

        TransactionException? afterCommit = await Assert.That(
                () => producer.ProduceAsync(topic, "stray", "after-commit", cancellationToken).AsTask())
            .Throws<TransactionException>();
        await Assert.That(afterCommit!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(() => producer.FireAsync(topic, "stray", "fire-after-commit").AsTask())
            .Throws<TransactionException>();

        await using (ITransaction<string, string> second = producer.BeginTransaction())
        {
            await producer.ProduceAsync(topic, "key", "second", cancellationToken);
            await second.CommitAsync(cancellationToken);
        }

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-outside-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadUncommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        // Read uncommitted, so a stray record would show up whatever its transaction's outcome.
        var values = new List<string>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        while (values.Count < 2)
        {
            Consumer.ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
            if (record is null)
            {
                break;
            }

            values.Add(record.Value.Value);
        }

        await Assert.That(values).IsEquivalentTo(["first", "second"], StringComparer.Ordinal);
        WatermarkOffsets watermarks = await consumer.QueryWatermarkOffsetsAsync(new TopicPartition(topic, 0), cts.Token);
        // Two records and two commit markers: nothing else was written.
        await Assert.That(watermarks.High).IsEqualTo(4);
    }

    [Test]
    public async Task Transaction_Abort_MessagesNotVisible()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-abort-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "abort-key",
                Value = "abort-value"
            }, CancellationToken.None);

            await txn.AbortAsync();
        }

        // Now produce a committed message to verify the consumer works
        await using (ITransaction<string, string> txn2 = producer.BeginTransaction())
        {
            await txn2.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "committed-key",
                Value = "committed-value"
            }, CancellationToken.None);

            await txn2.CommitAsync();
        }

        // Consume with read_committed - should only see the committed message
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Value).IsEqualTo("committed-value");
    }

    /// <summary>
    /// The abort settles every record of the transaction before EndTxn(abort): records still
    /// buffered in the accumulator (a long linger keeps them there unless the sender drains them
    /// early) fail with TransactionAborted and are never sent, and records already sent are
    /// answered first, so none of them joins the next transaction. The next transaction then
    /// commits under the epoch the abort left, from sequence 0 (a stale sequence or epoch would be
    /// rejected by the broker), and a read_committed consumer sees exactly its records.
    /// </summary>
    [Test]
    [Timeout(120_000)]
    public async Task Transaction_AbortWithBufferedRecords_FailsThemAndTheNextTransactionCommitsOnlyItsOwn(
        CancellationToken cancellationToken)
    {
        const int AbortedCount = 20;
        const int CommittedCount = 5;
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-abort-drain-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromSeconds(30))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.InitTransactionsAsync(cancellationToken);

        // The abort must drain buffered records, so finish topic discovery before sending.
        await producer.GetPartitionsForAsync(topic, cancellationToken);

        var abortedProduces = new Task<RecordMetadata>[AbortedCount];
        await using (ITransaction<string, string> aborted = producer.BeginTransaction())
        {
            for (int i = 0; i < AbortedCount; i++)
            {
                abortedProduces[i] = aborted.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"aborted-{i}",
                    Value = $"aborted-{i}"
                }, cancellationToken).AsTask();
            }

            await aborted.AbortAsync(cancellationToken);
        }

        // The abort does not return before every record of the transaction is settled: sent and
        // answered (the abort marker then hides it), or failed with TransactionAborted and never
        // sent. Which one depends on whether the sender drained the batch before the abort.
        foreach (Task<RecordMetadata> produce in abortedProduces)
        {
            await Assert.That(produce.IsCompleted).IsTrue();
            if (produce.IsFaulted)
            {
                Exception? exception = produce.Exception!.InnerException;
                await Assert.That(exception).IsTypeOf<ProduceException>();
                await Assert.That(((ProduceException)exception!).Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
            }
        }

        await using (ITransaction<string, string> committed = producer.BeginTransaction())
        {
            var committedProduces = new Task<RecordMetadata>[CommittedCount];
            for (int i = 0; i < CommittedCount; i++)
            {
                committedProduces[i] = committed.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"committed-{i}",
                    Value = $"committed-{i}"
                }, cancellationToken).AsTask();
            }

            await committed.CommitAsync(cancellationToken);
            await Task.WhenAll(committedProduces);
        }

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        // Read until the committed records have arrived, then keep reading briefly so a record
        // of the aborted transaction that leaked into the committed one would show up too.
        var values = new List<string>();
        var quietTimeout = TimeSpan.FromSeconds(30);
        while (true)
        {
            Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(quietTimeout, cancellationToken);
            if (consumed is null)
            {
                break;
            }

            values.Add(consumed.Value.Value);
            if (values.Count >= CommittedCount)
            {
                quietTimeout = TimeSpan.FromSeconds(3);
            }
        }

        string[] expected = Enumerable.Range(0, CommittedCount).Select(i => $"committed-{i}").ToArray();
        await Assert.That(values).IsEquivalentTo(expected, StringComparer.Ordinal);
    }

    /// <summary>
    /// Batches larger than the topic's max.message.bytes are split (KIP-126) while later batches
    /// of the same partition are already in flight. The broker appends none of a rejected batch,
    /// so the batches behind it come back with OUT_OF_ORDER_SEQUENCE_NUMBER; they are resent
    /// behind the split children instead of failing the transaction (#3823). The transaction
    /// commits, and a read_committed consumer sees every record once, in order.
    /// </summary>
    [Test]
    [Timeout(120_000)]
    public async Task Transaction_BatchesSplitForTheTopicLimit_CommitsEveryRecordInOrder(
        CancellationToken cancellationToken)
    {
        const int RecordCount = 400;
        string topic = $"txn-split-{Guid.NewGuid():N}";
        await using (IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build())
        {
            await admin.CreateTopicsAsync([
                new NewTopic
                {
                    Name = topic,
                    NumPartitions = 1,
                    ReplicationFactor = 1,
                    // Each 64 KiB producer batch is four times the limit, so it is split.
                    Configs = new Dictionary<string, string> { ["max.message.bytes"] = "16384" }
                }
            ], cancellationToken: cancellationToken);
        }

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-split-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithBatchSize(64 * 1024)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.InitTransactionsAsync(cancellationToken);

        // Commit fences sends still waiting for metadata. Resolve the topic first so the
        // concurrent sends exercise batch splitting and commit flushes the appended records.
        await producer.GetPartitionsForAsync(topic, cancellationToken);

        string payload = new string('x', 1_000);
        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            var produces = new Task<RecordMetadata>[RecordCount];
            for (int i = 0; i < RecordCount; i++)
            {
                produces[i] = transaction.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Value = payload
                }, cancellationToken).AsTask();
            }

            await transaction.CommitAsync(cancellationToken);
            await Task.WhenAll(produces);
        }

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var keys = new List<string>();
        while (keys.Count < RecordCount)
        {
            Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
            if (consumed is null)
            {
                break;
            }

            keys.Add(consumed.Value.Key!);
        }

        string[] expected = Enumerable.Range(0, RecordCount)
            .Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        await Assert.That(keys).IsEquivalentTo(expected, StringComparer.Ordinal, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Transaction_ComponentwiseProduce_CommitAndAbortSemantics()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-componentwise-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Aborted componentwise produce must not be visible to read_committed consumers
        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            await txn.ProduceAsync(topic, "aborted-key", "aborted-value", CancellationToken.None);
            await txn.AbortAsync();
        }

        // Committed componentwise produce must round-trip key and value
        await using (ITransaction<string, string> txn2 = producer.BeginTransaction())
        {
            RecordMetadata metadata = await txn2.ProduceAsync(
                topic, "committed-key", "committed-value", CancellationToken.None);
            await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);

            await txn2.CommitAsync();
        }

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Key).IsEqualTo("committed-key");
        await Assert.That(consumed!.Value.Value).IsEqualTo("committed-value");
    }

    /// <summary>
    /// The failed record never reached a batch: the topic lookup or the size check refused it. The
    /// commit must not hide that it is missing.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(120_000)]
    public async Task Transaction_RecordFailsBeforeItIsQueued_CommitThrowsAndNothingIsVisible(
        bool invalidTopic,
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-unqueued-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);

        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            await transaction.ProduceAsync(topic, "key", "aborted", cancellationToken);
            await Assert.That(async () => await transaction.ProduceAsync(
                    invalidTopic ? "bad name!" : topic,
                    "key",
                    invalidTopic ? "lost" : new string('x', 2 * 1024 * 1024),
                    cancellationToken))
                .Throws<KafkaException>();

            await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
                .Throws<AbortableTransactionException>();
            await transaction.AbortAsync(cancellationToken);
        }

        await using (ITransaction<string, string> next = producer.BeginTransaction())
        {
            await next.ProduceAsync(topic, "key", "committed", cancellationToken);
            await next.CommitAsync(cancellationToken);
        }

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-unqueued-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);
        Consumer.ConsumeResult<string, string>? first =
            await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(first?.Value).IsEqualTo("committed");
    }

    [Test]
    public async Task Transaction_MultipleMessages_AllCommitted()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-multi-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            for (int i = 0; i < 5; i++)
            {
                await txn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-{i}",
                    Value = $"value-{i}"
                }, CancellationToken.None);
            }

            await txn.CommitAsync();
        }

        // Consume all 5 messages
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (Consumer.ConsumeResult<string, string> batch in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(batch.Value);
            if (messages.Count >= 5)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(5);
    }

    [Test]
    public async Task Transaction_CommitThenBeginAnother_Succeeds()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-multi-txn-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // First transaction
        await using (ITransaction<string, string> txn1 = producer.BeginTransaction())
        {
            await txn1.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "txn1-key",
                Value = "txn1-value"
            }, CancellationToken.None);
            await txn1.CommitAsync();
        }

        // Second transaction
        await using (ITransaction<string, string> txn2 = producer.BeginTransaction())
        {
            await txn2.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "txn2-key",
                Value = "txn2-value"
            }, CancellationToken.None);
            await txn2.CommitAsync();
        }

        // Both messages should be visible
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (Consumer.ConsumeResult<string, string> batch in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(batch.Value);
            if (messages.Count >= 2)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(2);
    }

    /// <summary>
    /// A transaction without records or offsets has nothing to end on the broker, which answers
    /// InvalidTxnState when asked to (#4663). Completing one must succeed, as the first transaction
    /// of the producer and after another one, and leave the producer usable.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(60_000)]
    public async Task Transaction_WithoutRecordsOrOffsets_Completes(bool commit, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-empty-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.InitTransactionsAsync(cancellationToken);

        await CompleteEmptyAsync(sendEmptyOffsets: false);
        await ProduceAndCommitAsync("first");
        await CompleteEmptyAsync(sendEmptyOffsets: false);
        await CompleteEmptyAsync(sendEmptyOffsets: true);
        await ProduceAndCommitAsync("second");

        await AssertCommittedValuesAsync(topic, ["first", "second"], cancellationToken);

        async Task CompleteEmptyAsync(bool sendEmptyOffsets)
        {
            await using ITransaction<string, string> transaction = producer.BeginTransaction();
            if (sendEmptyOffsets)
            {
                await transaction.SendOffsetsToTransactionAsync([], $"txn-empty-group-{Guid.NewGuid():N}", cancellationToken);
            }

            await (commit ? transaction.CommitAsync(cancellationToken) : transaction.AbortAsync(cancellationToken));
        }

        async Task ProduceAndCommitAsync(string value)
        {
            await using ITransaction<string, string> transaction = producer.BeginTransaction();
            await transaction.ProduceAsync(topic, "key", value, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// A transaction whose only produce failed is not an empty transaction: the commit must throw,
    /// also after an earlier transaction committed, and an abort makes the producer usable again.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(60_000)]
    public async Task Transaction_CommitAfterFailedProduce_Throws(
        bool afterSuccessfulTransaction,
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-failed-produce-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.InitTransactionsAsync(cancellationToken);

        if (afterSuccessfulTransaction)
        {
            await using ITransaction<string, string> first = producer.BeginTransaction();
            await first.ProduceAsync(topic, "key", "first", cancellationToken);
            await first.CommitAsync(cancellationToken);
        }

        await using (ITransaction<string, string> failed = producer.BeginTransaction())
        {
            await Assert.That(() => failed.ProduceAsync("bad name!", "key", "lost", cancellationToken).AsTask())
                .Throws<ProduceException>();
            await Assert.That(() => failed.CommitAsync(cancellationToken).AsTask())
                .Throws<AbortableTransactionException>();
            await failed.AbortAsync(cancellationToken);
        }

        await using (ITransaction<string, string> last = producer.BeginTransaction())
        {
            await last.ProduceAsync(topic, "key", "last", cancellationToken);
            await last.CommitAsync(cancellationToken);
        }

        await AssertCommittedValuesAsync(
            topic,
            afterSuccessfulTransaction ? ["first", "last"] : ["last"],
            cancellationToken);
    }

    /// <summary>
    /// A commit with a token that is already cancelled leaves the transaction open on the broker. The
    /// caller must abort it, so its record cannot join the next transaction.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task Transaction_CommitWithCancelledToken_RecordDoesNotJoinTheNextTransaction(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-cancelled-commit-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.InitTransactionsAsync(cancellationToken);

        await using (ITransaction<string, string> cancelled = producer.BeginTransaction())
        {
            await cancelled.ProduceAsync(topic, "key", "cancelled", cancellationToken);
            await Assert.That(() => cancelled.CommitAsync(new CancellationToken(canceled: true)).AsTask())
                .Throws<OperationCanceledException>();
            await Assert.That(() => producer.BeginTransaction()).Throws<InvalidOperationException>();
            await cancelled.AbortAsync(cancellationToken);
        }

        await using (ITransaction<string, string> next = producer.BeginTransaction())
        {
            await next.ProduceAsync(topic, "key", "next", cancellationToken);
            await next.CommitAsync(cancellationToken);
        }

        await AssertCommittedValuesAsync(topic, ["next"], cancellationToken);
    }

    private async Task AssertCommittedValuesAsync(string topic, string[] expected, CancellationToken cancellationToken)
    {
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        var values = new List<string>();
        await foreach (Consumer.ConsumeResult<string, string> result in consumer.ConsumeAsync(cancellationToken))
        {
            values.Add(result.Value);
            if (values.Count == expected.Length)
            {
                break;
            }
        }

        await Assert.That(string.Join(",", values)).IsEqualTo(string.Join(",", expected));
    }
}
