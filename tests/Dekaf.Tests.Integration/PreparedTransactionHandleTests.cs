using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for KIP-939 prepared transactions completed through the producer.
/// They need a broker that finalizes <c>transaction.version</c> 3; on older brokers
/// <c>InitTransactionsAsync</c> refuses two-phase commit and the tests skip.
/// </summary>
[Category("Transaction")]
public class PreparedTransactionHandleTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task CompletedThroughProducer_StaleHandleDisposal_LeavesTheNextTransactionOpen()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-2pc-stale-handle-{Guid.NewGuid():N}")
            .WithTwoPhaseCommit()
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await InitTwoPhaseCommitOrSkipAsync(producer);

        ITransaction<string, string> first = producer.BeginTransaction();
        await first.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "a",
            Value = "first"
        }, CancellationToken.None);
        PreparedTransactionState prepared = await first.PrepareAsync();
        await producer.CompletePreparedTransactionAsync(prepared, committed: true);

        await using (ITransaction<string, string> second = producer.BeginTransaction())
        {
            await second.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "b",
                Value = "second"
            }, CancellationToken.None);

            // Before the fix, disposing the completed handle aborted the second transaction.
            await first.DisposeAsync();
            await Assert.That(async () => await first.AbortAsync()).Throws<InvalidOperationException>();

            await second.CommitAsync();
        }

        await using Consumer.IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-2pc-stale-handle-consumer-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        List<Consumer.ConsumeResult<string, string>> messages = await ConsumeMessagesAsync(consumer, 2);

        await Assert.That(messages).Count().IsEqualTo(2);
        await Assert.That(messages[0].Value).IsEqualTo("first");
        await Assert.That(messages[1].Value).IsEqualTo("second");
    }

    /// <summary>
    /// Completing an empty prepared transaction relies on the broker accepting EndTxn(abort) without a
    /// transaction and bumping the epoch. That is transaction.version 2 behavior, so the test sets the
    /// prepared state itself instead of needing a broker with two-phase commit.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EmptyPreparedTransaction_Commit_BumpsTheProducerEpoch(bool afterCommittedTransaction)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"txn-empty-prepared-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.InitTransactionsAsync();

        var kafkaProducer = (KafkaProducer<string, string>)producer;
        if (!kafkaProducer._currentTransactionUsesTV2)
        {
            Skip.Test($"Kafka {KafkaContainerDefault.ImageTag} does not finalize transaction.version 2.");
        }

        if (afterCommittedTransaction)
        {
            await ProduceAndCommitAsync("first");
        }

        PreparedTransactionState before = CurrentIdentity();
        await using (ITransaction<string, string> empty = producer.BeginTransaction())
        {
            kafkaProducer._preparedTransactionState = before;
            await empty.CommitAsync();
        }

        await Assert.That(CurrentIdentity()).IsNotEqualTo(before);
        await ProduceAndCommitAsync("last");

        PreparedTransactionState CurrentIdentity()
        {
            return new PreparedTransactionState(
                kafkaProducer.RecordAccumulator.ProducerId,
                kafkaProducer.RecordAccumulator.ProducerEpoch);
        }

        async Task ProduceAndCommitAsync(string value)
        {
            await using ITransaction<string, string> transaction = producer.BeginTransaction();
            await transaction.ProduceAsync(topic, "key", value, CancellationToken.None);
            await transaction.CommitAsync();
        }
    }

    private static async Task InitTwoPhaseCommitOrSkipAsync(IKafkaProducer<string, string> producer)
    {
        try
        {
            await producer.InitTransactionsAsync();
        }
        catch (BrokerVersionException ex)
        {
            Skip.Test($"KIP-939 two-phase commit needs transaction.version 3, which Kafka {KafkaContainerDefault.ImageTag} does not finalize (#3894): {ex.Message}");
        }
    }
}
