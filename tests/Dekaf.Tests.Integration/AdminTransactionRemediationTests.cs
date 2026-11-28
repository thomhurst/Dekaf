using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

[Category("Transaction")]
public sealed class AdminTransactionRemediationTests(KafkaTestContainer kafka) : TransactionalKafkaIntegrationTest(kafka)
{
    [Test]
    public async Task DescribeTransactionsAsync_V0Broker_ReturnsDescriptionWithoutLastUpdateTimestamp()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"admin-describe-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "describe-key",
            Value = "describe-value"
        }, CancellationToken.None);

        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        IReadOnlyDictionary<string, TransactionDescription> descriptions = await admin.DescribeTransactionsAsync([txnId]);
        TransactionDescription description = descriptions[txnId];

        await Assert.That(description.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(description.TransactionState).IsEqualTo("Ongoing");
        await Assert.That(description.TransactionStartTimeMs).IsGreaterThan(0);
        await Assert.That(description.TransactionLastUpdateTimeMs).IsNull();
        await Assert.That(description.TopicPartitions).Contains(new TopicPartition(topic, 0));

        await transaction.AbortAsync();
    }

    [Test]
    public async Task FenceProducersAsync_FencesActiveTransactionalProducer()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"admin-fence-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "fenced-key",
            Value = "fenced-value"
        }, CancellationToken.None);

        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        IReadOnlyDictionary<string, FenceProducersResultInfo> results = await admin.FenceProducersAsync([txnId]);

        await Assert.That(results[txnId].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[txnId].ProducerId).IsGreaterThanOrEqualTo(0);

        Func<Task> commit = () => transaction.CommitAsync().AsTask();
        await Assert.That(commit).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task ForceTerminateTransactionAsync_TerminatesActiveTransactionalProducer()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"admin-force-terminate-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "terminated-key",
            Value = "terminated-value"
        }, CancellationToken.None);

        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        ForceTerminateTransactionResultInfo result = await admin.ForceTerminateTransactionAsync(txnId);

        await Assert.That(result.TransactionalId).IsEqualTo(txnId);
        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.ProducerId).IsGreaterThanOrEqualTo(0);
        Func<Task> commit = () => transaction.CommitAsync().AsTask();
        await Assert.That(commit).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task AbortTransactionAsync_ReplayedAfterSuccess_StillSucceeds()
    {
        // A replay after a lost response sends the same WriteTxnMarkers abort again. The broker
        // must answer it as it answered the first, or the retry would report a false failure.
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var topicPartition = new TopicPartition(topic, 0);
        string hungTxnId = $"admin-abort-replay-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> hungProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(hungTxnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await hungProducer.InitTransactionsAsync();
        ITransaction<string, string> hungTransaction = hungProducer.BeginTransaction();

        try
        {
            await hungTransaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = 0,
                Key = "aborted-key",
                Value = "aborted-value"
            }, CancellationToken.None);

            await using IAdminClient admin = KafkaContainer.CreateAdminClient();
            IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo> producerState = await admin.DescribeProducersAsync([topicPartition]);
            ActiveProducerDescription activeProducer = producerState[topicPartition].ActiveProducers
                .Single(producer => producer.CurrentTransactionStartOffset >= 0);
            var spec = new AbortTransactionSpec
            {
                TopicPartition = topicPartition,
                ProducerId = activeProducer.ProducerId,
                ProducerEpoch = checked((short)activeProducer.ProducerEpoch),
                CoordinatorEpoch = activeProducer.CoordinatorEpoch
            };

            AbortTransactionResultInfo first = await admin.AbortTransactionAsync(spec);
            AbortTransactionResultInfo replay = await admin.AbortTransactionAsync(spec);

            await Assert.That(first.ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(replay.ErrorCode).IsEqualTo(ErrorCode.None);
        }
        finally
        {
            try
            {
                await hungTransaction.DisposeAsync();
            }
            catch (TransactionException)
            {
                // The transaction was aborted underneath the producer.
            }
            catch (KafkaException)
            {
                // The transaction was aborted underneath the producer.
            }
        }
    }

    [Test]
    public async Task AbortTransactionAsync_WritesAbortMarkerForOpenTransaction()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var topicPartition = new TopicPartition(topic, 0);
        string hungTxnId = $"admin-abort-hung-{Guid.NewGuid():N}";
        string laterTxnId = $"admin-abort-later-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> hungProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(hungTxnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await hungProducer.InitTransactionsAsync();
        ITransaction<string, string> hungTransaction = hungProducer.BeginTransaction();

        try
        {
            await hungTransaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = 0,
                Key = "aborted-key",
                Value = "aborted-value"
            }, CancellationToken.None);

            await using IAdminClient admin = KafkaContainer.CreateAdminClient();
            IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo> producerState = await admin.DescribeProducersAsync([topicPartition]);
            ActiveProducerDescription activeProducer = producerState[topicPartition].ActiveProducers
                .Single(producer => producer.CurrentTransactionStartOffset >= 0);

            AbortTransactionResultInfo abortResult = await admin.AbortTransactionAsync(new AbortTransactionSpec
            {
                TopicPartition = topicPartition,
                ProducerId = activeProducer.ProducerId,
                ProducerEpoch = checked((short)activeProducer.ProducerEpoch),
                CoordinatorEpoch = activeProducer.CoordinatorEpoch
            });

            await Assert.That(abortResult.ErrorCode).IsEqualTo(ErrorCode.None);

            await using IKafkaProducer<string, string> laterProducer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithTransactionalId(laterTxnId)
                .WithAcks(Acks.All)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            await laterProducer.InitTransactionsAsync();
            await using (ITransaction<string, string> laterTransaction = laterProducer.BeginTransaction())
            {
                await laterTransaction.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = "later-key",
                    Value = "later-value"
                }, CancellationToken.None);
                await laterTransaction.CommitAsync();
            }

            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId($"admin-abort-verify-{Guid.NewGuid():N}")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithIsolationLevel(IsolationLevel.ReadCommitted)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            consumer.Subscribe(topic);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

            await Assert.That(result).IsNotNull();
            await Assert.That(result!.Value.Key).IsEqualTo("later-key");
            await Assert.That(result.Value.Value).IsEqualTo("later-value");
        }
        finally
        {
            try
            {
                await hungTransaction.DisposeAsync();
            }
            catch (TransactionException)
            {
                // Best-effort cleanup after the admin abort has already ended the broker transaction.
            }
        }
    }
}
