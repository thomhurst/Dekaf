using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// A partition moves to another consumer while the first one processes its records. Covers the
/// ownership rule of the exactly-once examples in docs/docs/producer/transactions.md. A revocation
/// waits for the consumer's next read, so a partition moves during processing only when the
/// consumer loses it; these tests lose it by letting processing outlast the max poll interval.
/// </summary>
[Category("Transaction")]
[SupportsKafka(400)]
public sealed class ExactlyOnceRebalanceTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const int MessageCount = 3;

    private static readonly string[] s_expectedOutput = ["V0", "V1", "V2"];

    // Long enough for the first read and its processing, short enough to expire while a test waits.
    private static readonly TimeSpan s_shortMaxPollInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Why the guide needs the rule, and why it rules out a batch that spans reads: the broker checks
    /// the member and its epoch, not which partitions the member owns. A revocation that a read
    /// delivers while the batch fills moves the partition, and the metadata read afterwards is
    /// current, so the commit for the revoked partition's records is accepted.
    /// </summary>
    [Test]
    public async Task BatchSpanningARevocation_WithoutOwnershipCheck_CommitsDuplicateOutput()
    {
        await using Scenario scenario = await StartScenarioAsync();
        await using IAsyncEnumerator<ConsumeResult<string, string>> reads =
            scenario.Consumer.ConsumeAsync(scenario.Token).GetAsyncEnumerator(scenario.Token);
        var batch = new List<ConsumeResult<string, string>>();
        while (batch.Count < MessageCount)
        {
            await Assert.That(await reads.MoveNextAsync()).IsTrue();
            batch.Add(reads.Current);
        }

        // The batch waits for one more record. The read waiting for it delivers the revocation, the
        // second consumer commits the input, and a filler record then completes the batch.
        Task<bool> filling = reads.MoveNextAsync().AsTask();
        await scenario.MovePartitionAsync();
        await scenario.ProduceFillerAsync();
        await Assert.That(await filling).IsTrue();

        await using (ITransaction<string, string> transaction = scenario.Producer.BeginTransaction())
        {
            foreach (ConsumeResult<string, string> message in batch)
            {
                await transaction.ProduceAsync(
                    scenario.OutputTopic, message.Key, message.Value.ToUpperInvariant(), scenario.Token);
            }

            ConsumeResult<string, string> last = batch[^1];
            await transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset(last.Topic, last.Partition, last.Offset + 1)],
                scenario.Consumer.ConsumerGroupMetadata!,
                scenario.Token);
            await transaction.CommitAsync(scenario.Token);
        }

        List<string> output = await scenario.ReadCommittedOutputAsync();
        await Assert.That(output).IsEquivalentTo([.. s_expectedOutput, .. s_expectedOutput]);
    }

    [Test]
    public async Task GuideLoop_PartitionLostDuringProcessing_DoesNotCommit()
    {
        await using Scenario scenario = await StartScenarioAsync(s_shortMaxPollInterval);

        await foreach (ConsumeBatch<string, string> batch in scenario.Consumer.ConsumeBatchAsync(scenario.Token))
        {
            (int committed, IReadOnlyList<Exception> failures) = await TransactionsGuideLoop.ProcessAsync(
                scenario.Consumer,
                scenario.Producer,
                batch,
                scenario.OutputTopic,
                scenario.Token,
                afterProcessing: _ => scenario.LosePartitionAsync());

            await Assert.That(committed).IsEqualTo(0);
            await Assert.That(failures).IsEmpty();
            break;
        }

        List<string> output = await scenario.ReadCommittedOutputAsync();
        await Assert.That(output).IsEquivalentTo(s_expectedOutput);
    }

    /// <summary>
    /// Processing that always fails never reaches the check before the commit, so the loop must also
    /// check before each retry. Otherwise it stays on a batch that another consumer has committed.
    /// </summary>
    [Test]
    public async Task GuideLoop_PartitionLostWhileProcessingKeepsFailing_StopsRetrying()
    {
        await using Scenario scenario = await StartScenarioAsync(s_shortMaxPollInterval);

        await foreach (ConsumeBatch<string, string> batch in scenario.Consumer.ConsumeBatchAsync(scenario.Token))
        {
            (int committed, IReadOnlyList<Exception> failures) = await TransactionsGuideLoop.ProcessAsync(
                scenario.Consumer,
                scenario.Producer,
                batch,
                scenario.OutputTopic,
                scenario.Token,
                afterProcessing: async attempt =>
                {
                    // The first retry runs because the partition has not moved yet.
                    if (attempt == 1)
                    {
                        await scenario.LosePartitionAsync();
                    }

                    throw new IOException("Injected processing failure");
                });

            await Assert.That(committed).IsEqualTo(0);
            await Assert.That(failures).Count().IsEqualTo(2);
            await Assert.That(failures.All(static failure => failure is IOException)).IsTrue();
            break;
        }

        List<string> output = await scenario.ReadCommittedOutputAsync();
        await Assert.That(output).IsEquivalentTo(s_expectedOutput);
    }

    /// <summary>
    /// The metadata is read before the ownership check, so a partition that moves after the check
    /// leaves the transaction with the membership it lost, which the broker rejects. The retry then
    /// sees the move.
    /// </summary>
    [Test]
    public async Task GuideLoop_PartitionLostAfterOwnershipCheck_BrokerRejectsOffsets()
    {
        await using Scenario scenario = await StartScenarioAsync(s_shortMaxPollInterval);

        await foreach (ConsumeBatch<string, string> batch in scenario.Consumer.ConsumeBatchAsync(scenario.Token))
        {
            (int committed, IReadOnlyList<Exception> failures) = await TransactionsGuideLoop.ProcessAsync(
                scenario.Consumer,
                scenario.Producer,
                batch,
                scenario.OutputTopic,
                scenario.Token,
                afterOwnershipCheck: _ => scenario.LosePartitionAsync());

            await Assert.That(committed).IsEqualTo(0);
            await Assert.That(failures).Count().IsEqualTo(1);
            break;
        }

        List<string> output = await scenario.ReadCommittedOutputAsync();
        await Assert.That(output).IsEquivalentTo(s_expectedOutput);
    }

    private async Task<Scenario> StartScenarioAsync(TimeSpan? maxPollInterval = null)
    {
        string inputTopic = await KafkaContainer.CreateTestTopicAsync();
        string fillerTopic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string outputTopic = await KafkaContainer.CreateTestTopicAsync();

        var scenario = new Scenario(KafkaContainer.BootstrapServers, inputTopic, outputTopic, maxPollInterval);
        try
        {
            await scenario.StartAsync(fillerTopic);
            return scenario;
        }
        catch
        {
            await scenario.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// The first consumer subscribes to the one-partition input topic and to an empty filler topic.
    /// The second subscribes to the input topic only, so the broker can balance the group in one way:
    /// it moves the input partition to the second consumer.
    /// </summary>
    private sealed class Scenario(
        string bootstrapServers,
        string inputTopic,
        string outputTopic,
        TimeSpan? maxPollInterval) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(90));
        private readonly string _groupId = $"eo-rebalance-{Guid.NewGuid():N}";
        private readonly List<IAsyncDisposable> _clients = [];
        private string _fillerTopic = null!;

        public CancellationToken Token => _cts.Token;

        public string OutputTopic => outputTopic;

        public IKafkaConsumer<string, string> Consumer
        {
            get; private set;
        } = null!;

        public IKafkaProducer<string, string> Producer
        {
            get; private set;
        } = null!;

        public async Task StartAsync(string fillerTopic)
        {
            // One transaction writes the input, so the first fetch returns every record.
            IKafkaProducer<string, string> source = await CreateTransactionalProducerAsync();
            await using (ITransaction<string, string> transaction = source.BeginTransaction())
            {
                for (int i = 0; i < MessageCount; i++)
                {
                    await transaction.ProduceAsync(inputTopic, $"k{i}", $"v{i}", Token);
                }

                await transaction.CommitAsync(Token);
            }

            Producer = await CreateTransactionalProducerAsync();
            Consumer = await CreateConsumerAsync(_groupId, maxPollInterval);
            Consumer.Subscribe(inputTopic, fillerTopic);
            _fillerTopic = fillerTopic;
        }

        /// <summary>
        /// Moves the input partition to a second consumer, which processes and commits every record.
        /// The first consumer must be reading meanwhile: its read delivers the revocation. Returns when
        /// the first consumer has the epoch that follows the revocation.
        /// </summary>
        public async Task MovePartitionAsync()
        {
            int epochBefore = Consumer.ConsumerGroupMetadata!.GenerationId;
            await ProcessWithSecondConsumerAsync();
            await WaitForEpochAfterAsync(epochBefore);
        }

        /// <summary>
        /// Waits until the first consumer, which is not reading, exceeds its max poll interval and gives
        /// the input partition up, then lets a second consumer process and commit every record.
        /// </summary>
        public async Task LosePartitionAsync()
        {
            var input = new TopicPartition(inputTopic, 0);
            while (ConsumerInternals.CoordinatorAssignment(Consumer).Contains(input))
            {
                await Task.Delay(50, Token);
            }

            await ProcessWithSecondConsumerAsync();
        }

        /// <summary>Produces one record to the filler topic, which only the first consumer reads.</summary>
        public async Task ProduceFillerAsync()
        {
            IKafkaProducer<string, string> producer = await CreateTransactionalProducerAsync();
            await using ITransaction<string, string> transaction = producer.BeginTransaction();
            await transaction.ProduceAsync(_fillerTopic, "filler", "filler", Token);
            await transaction.CommitAsync(Token);
        }

        private async Task ProcessWithSecondConsumerAsync()
        {
            IKafkaProducer<string, string> producer = await CreateTransactionalProducerAsync();
            IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(_groupId, maxPollInterval: null);
            consumer.Subscribe(inputTopic);

            int processed = 0;
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(Token))
            {
                (int committed, _) = await TransactionsGuideLoop.ProcessAsync(
                    consumer, producer, batch, outputTopic, Token);
                processed += committed;
                if (processed >= MessageCount)
                {
                    break;
                }
            }
        }

        public async Task<List<string>> ReadCommittedOutputAsync()
        {
            // A marker after the output bounds the read, so a duplicate record cannot go unnoticed.
            const string Marker = "end-of-output";
            IKafkaProducer<string, string> markerProducer = await CreateTransactionalProducerAsync();
            await using (ITransaction<string, string> transaction = markerProducer.BeginTransaction())
            {
                await transaction.ProduceAsync(outputTopic, Marker, Marker, Token);
                await transaction.CommitAsync(Token);
            }

            IKafkaConsumer<string, string> consumer = await CreateConsumerAsync($"{_groupId}-verify", maxPollInterval: null);
            consumer.Subscribe(outputTopic);

            var output = new List<string>();
            await foreach (ConsumeResult<string, string> message in consumer.ConsumeAsync(Token))
            {
                if (message.Key == Marker)
                {
                    break;
                }

                output.Add(message.Value);
            }

            return output;
        }

        public async ValueTask DisposeAsync()
        {
            for (int i = _clients.Count - 1; i >= 0; i--)
            {
                await _clients[i].DisposeAsync();
            }

            _cts.Dispose();
        }

        private async Task WaitForEpochAfterAsync(int epoch)
        {
            while (Consumer.ConsumerGroupMetadata is not { } metadata || metadata.GenerationId <= epoch)
            {
                await Task.Delay(50, Token);
            }
        }

        private async Task<IKafkaProducer<string, string>> CreateTransactionalProducerAsync()
        {
            IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(bootstrapServers)
                .WithTransactionalId($"eo-rebalance-txn-{Guid.NewGuid():N}")
                .WithAcks(Acks.All)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
            _clients.Add(producer);
            await producer.InitTransactionsAsync(Token);
            return producer;
        }

        private async Task<IKafkaConsumer<string, string>> CreateConsumerAsync(string groupId, TimeSpan? maxPollInterval)
        {
            ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(bootstrapServers)
                .WithGroupId(groupId)
                .WithGroupRemoteAssignor("uniform")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithOffsetCommitMode(OffsetCommitMode.Manual)
                .WithIsolationLevel(IsolationLevel.ReadCommitted)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory());
            if (maxPollInterval is { } interval)
            {
                builder = builder.WithMaxPollInterval(interval);
            }

            IKafkaConsumer<string, string> consumer = await builder.BuildAsync();
            _clients.Add(consumer);
            return consumer;
        }
    }
}
