using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for KIP-890 Transactions V2 behavior.
/// TV2 features (EndTxn epoch bump, skip post-abort InitProducerId)
/// are automatically active when connected to Kafka 4.0+ brokers that support transaction.version >= 2.
/// </summary>
[Category("Transaction")]
public class TransactionV2Tests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Transaction_Commit_ThenNewTransaction_Succeeds()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-v2-commit-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // First transaction: produce and commit
        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "k1",
                Value = "v1"
            }, CancellationToken.None);

            await txn.CommitAsync();
        }

        // Second transaction: should succeed with bumped epoch
        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "k2",
                Value = "v2"
            }, CancellationToken.None);

            await txn.CommitAsync();
        }

        // Verify both messages are visible
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-v2-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        List<Consumer.ConsumeResult<string, string>> messages = await ConsumeMessagesAsync(consumer, 2);

        await Assert.That(messages).Count().IsEqualTo(2);
    }

    [Test]
    public async Task Transaction_Abort_ThenNewTransaction_Succeeds()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-v2-abort-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // First transaction: produce and abort
        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "aborted-key",
                Value = "aborted-value"
            }, CancellationToken.None);

            await txn.AbortAsync();
        }

        // Second transaction after abort: should succeed
        // In TV2, this does NOT call InitProducerId -- the epoch bump from EndTxn is sufficient
        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "committed-key",
                Value = "committed-value"
            }, CancellationToken.None);

            await txn.CommitAsync();
        }

        // Verify only committed message visible
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-v2-abort-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Value).IsEqualTo("committed-value");
    }

    [Test]
    public async Task Transaction_MultipleAborts_ThenCommit_Succeeds()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-v2-multi-abort-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Three aborted transactions in a row
        for (int i = 0; i < 3; i++)
        {
            await using ITransaction<string, string> txn = producer.BeginTransaction();
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"aborted-{i}",
                Value = $"aborted-{i}"
            }, CancellationToken.None);
            await txn.AbortAsync();
        }

        // Fourth transaction: commit
        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "final",
                Value = "final-value"
            }, CancellationToken.None);
            await txn.CommitAsync();
        }

        // Verify only the committed message is visible
        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-v2-multi-abort-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        Consumer.ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Value).IsEqualTo("final-value");
    }

    /// <summary>
    /// #5071: a transaction that registers every record before awaiting any of them lets its first
    /// record linger with the rest of the burst instead of sealing it alone. Two transactions in a
    /// row run through the per-transaction deferral against a real broker, and every pipelined
    /// record must commit exactly once. The append decision itself is pinned deterministically, with
    /// the sender loops stopped, by AppLimitedLingerBypassTests; asserting it here would race the
    /// linger loop, which may seal the record after the awaited linger window (at most 2 ms).
    /// </summary>
    [Test]
    public async Task Transaction_PipelinedRecords_CommitExactlyOnce()
    {
        const int PartitionCount = 3;
        const int RecordsPerTransaction = 30;
        const int TransactionCount = 2;

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        string txnId = $"txn-v2-pipelined-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Caches the topic metadata, so the measured produces append synchronously, as in a
        // steady-state transaction loop, instead of waiting for a metadata fetch first.
        await using (ITransaction<string, string> warmUp = producer.BeginTransaction())
        {
            await warmUp.ProduceAsync(topic, "warm-up", "warm-up", CancellationToken.None);
            await warmUp.CommitAsync();
        }

        for (int txn = 0; txn < TransactionCount; txn++)
        {
            await using ITransaction<string, string> transaction = producer.BeginTransaction();
            var deliveries = new ValueTask<RecordMetadata>[RecordsPerTransaction];

            for (int i = 0; i < RecordsPerTransaction; i++)
            {
                deliveries[i] = transaction.ProduceAsync(topic, $"k-{txn}-{i}", $"v-{txn}-{i}", CancellationToken.None);
            }

            foreach (ValueTask<RecordMetadata> delivery in deliveries)
            {
                await delivery;
            }

            await transaction.CommitAsync();
        }

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-v2-pipelined-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        List<Consumer.ConsumeResult<string, string>> messages =
            await ConsumeMessagesAsync(consumer, (RecordsPerTransaction * TransactionCount) + 1);

        await Assert.That(messages.Select(static m => m.Value).Distinct().Count())
            .IsEqualTo((RecordsPerTransaction * TransactionCount) + 1);
    }

    /// <summary>
    /// Each transaction starts producing as soon as the previous EndTxn returns, while the
    /// coordinator may still be writing that transaction's markers. Under transaction version 2 the
    /// producer holds the first produce until the coordinator reports the previous transaction
    /// complete (#5072); under version 1 it enrolls each partition with AddPartitionsToTxn. Either
    /// way, read_committed sees every committed record once and no aborted record.
    /// </summary>
    [Test]
    public async Task BackToBackPipelinedTransactions_DeliverExactlyTheCommittedRecords()
    {
        const int Partitions = 4;
        const int Transactions = 12;
        const int RecordsPerTransaction = 20;
        const string EndMarkerKey = "end";
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: Partitions);
        string txnId = $"txn-v2-back-to-back-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        var committedKeys = new HashSet<string>();
        var abortedKeys = new HashSet<string>();
        var deliveries = new ValueTask<RecordMetadata>[RecordsPerTransaction];
        for (int transaction = 0; transaction < Transactions; transaction++)
        {
            bool commit = transaction % 4 != 3;
            await using ITransaction<string, string> txn = producer.BeginTransaction();
            for (int record = 0; record < RecordsPerTransaction; record++)
            {
                string key = $"{(commit ? "committed" : "aborted")}-{transaction}-{record}";
                (commit ? committedKeys : abortedKeys).Add(key);
                deliveries[record] = txn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = key,
                    Value = key,
                    Partition = record % Partitions
                }, CancellationToken.None);
            }

            foreach (ValueTask<RecordMetadata> delivery in deliveries)
            {
                await delivery;
            }

            if (commit)
            {
                await txn.CommitAsync();
            }
            else
            {
                await txn.AbortAsync();
            }
        }

        // The last transaction is aborted. A committed end marker on every partition gives the read a
        // known end point after it, so a leaked or duplicated record cannot sit unread past the count.
        await using (ITransaction<string, string> endTxn = producer.BeginTransaction())
        {
            for (int partition = 0; partition < Partitions; partition++)
            {
                await endTxn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = EndMarkerKey,
                    Value = EndMarkerKey,
                    Partition = partition
                }, CancellationToken.None);
            }

            await endTxn.CommitAsync();
        }

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-v2-back-to-back-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        var consumedKeys = new List<string>();
        int endMarkers = 0;
        using (var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            await foreach (Consumer.ConsumeResult<string, string> message in consumer.ConsumeAsync(readTimeout.Token))
            {
                if (message.Key == EndMarkerKey)
                {
                    if (++endMarkers == Partitions)
                    {
                        break;
                    }

                    continue;
                }

                consumedKeys.Add(message.Key!);
            }
        }

        await Assert.That(endMarkers).IsEqualTo(Partitions);
        await Assert.That(consumedKeys).Count().IsEqualTo(committedKeys.Count);
        await Assert.That(consumedKeys.Distinct().Count()).IsEqualTo(committedKeys.Count);
        await Assert.That(consumedKeys.Count(abortedKeys.Contains)).IsEqualTo(0);
        await Assert.That(consumedKeys.All(committedKeys.Contains)).IsTrue();
    }
}
