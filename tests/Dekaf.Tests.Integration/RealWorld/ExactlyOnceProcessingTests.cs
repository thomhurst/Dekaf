using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Tests for exactly-once processing semantics using consume-transform-produce with transactions.
/// </summary>
[Category("Transaction")]
public sealed class ExactlyOnceProcessingTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task ConsumeTransformProduce_WithTransactionalOffsetCommit_ExactlyOnceSemantics()
    {
        string inputTopic = await KafkaContainer.CreateTestTopicAsync();
        string outputTopic = await KafkaContainer.CreateTestTopicAsync();
        string consumerGroupId = $"eo-ctp-group-{Guid.NewGuid():N}";
        string txnId = $"eo-ctp-txn-{Guid.NewGuid():N}";
        const int MessageCount = 5;

        // Produce input messages
        await using IKafkaProducer<string, string> sourceProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < MessageCount; i++)
        {
            await sourceProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = inputTopic,
                Key = $"order-{i}",
                Value = $"{{\"orderId\":{i},\"amount\":{(i + 1) * 10.50}}}"
            }, CancellationToken.None);
        }

        // Consume-transform-produce pipeline with transactional offset commit
        await using IKafkaConsumer<string, string> pipelineConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(consumerGroupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        await using IKafkaProducer<string, string> txnProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await txnProducer.InitTransactionsAsync();

        pipelineConsumer.Subscribe(inputTopic);

        int processedCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in pipelineConsumer.ConsumeAsync(cts.Token))
        {
            await using ITransaction<string, string> txn = txnProducer.BeginTransaction();

            // Transform
            string transformed = $"{{\"original\":{msg.Value},\"processed\":true}}";

            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = outputTopic,
                Key = msg.Key,
                Value = transformed
            }, CancellationToken.None);

            // Commit consumer offsets as part of the transaction
            TopicPartitionOffset[] offsets = new[]
            {
                new TopicPartitionOffset(msg.Topic, msg.Partition, msg.Offset + 1)
            };
            await txn.SendOffsetsToTransactionAsync(offsets, consumerGroupId);
            await txn.CommitAsync();

            processedCount++;
            if (processedCount >= MessageCount)
            {
                break;
            }
        }

        // Verify output topic has all transformed messages
        await using IKafkaConsumer<string, string> outputConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eo-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        outputConsumer.Subscribe(outputTopic);

        var outputMessages = new List<ConsumeResult<string, string>>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in outputConsumer.ConsumeAsync(cts2.Token))
        {
            outputMessages.Add(msg);
            if (outputMessages.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(outputMessages).Count().IsEqualTo(MessageCount);

        for (int i = 0; i < MessageCount; i++)
        {
            ConsumeResult<string, string> msg = outputMessages.First(m => m.Key == $"order-{i}");
            await Assert.That(msg.Value).Contains("\"processed\":true");
        }
    }

    /// <summary>
    /// Runs the loop of the exactly-once examples in docs/docs/producer/transactions.md.
    /// </summary>
    [Test]
    public async Task BatchConsumeTransformProduce_FailedTransaction_RetryProcessesEveryPartition()
    {
        const int PartitionCount = 2;
        const int MessagesPerPartition = 4;
        const int MessageCount = PartitionCount * MessagesPerPartition;

        string inputTopic = await KafkaContainer.CreateTestTopicAsync(PartitionCount);
        string outputTopic = await KafkaContainer.CreateTestTopicAsync();
        string consumerGroupId = $"eo-batch-retry-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await using IKafkaProducer<string, string> sourceProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var expected = new List<string>();
        for (int partition = 0; partition < PartitionCount; partition++)
        {
            for (int i = 0; i < MessagesPerPartition; i++)
            {
                string value = $"p{partition}-v{i}";
                expected.Add(value.ToUpperInvariant());
                await sourceProducer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = inputTopic,
                    Partition = partition,
                    Key = value,
                    Value = value
                }, cts.Token);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(consumerGroupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"eo-batch-retry-txn-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync(cts.Token);
        consumer.Subscribe(inputTopic);

        var failedPartitions = new HashSet<int>();
        int committed = 0;

        // The first transaction of each partition fails after it produced its output.
        await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(cts.Token))
        {
            int partition = batch.Partition;
            (int batchCommitted, IReadOnlyList<Exception> failures) = await TransactionsGuideLoop.ProcessAsync(
                consumer,
                producer,
                batch,
                outputTopic,
                cts.Token,
                afterProcessing: _ => failedPartitions.Add(partition)
                    ? throw new IOException("Injected processing failure")
                    : Task.CompletedTask);

            if (failures.FirstOrDefault(static failure => failure is not IOException) is { } unexpected)
            {
                throw new InvalidOperationException("The transaction failed for another reason.", unexpected);
            }

            committed += batchCommitted;
            if (committed >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(failedPartitions).Count().IsEqualTo(PartitionCount);

        for (int partition = 0; partition < PartitionCount; partition++)
        {
            long? committedOffset = await consumer.GetCommittedOffsetAsync(new TopicPartition(inputTopic, partition), cts.Token);
            await Assert.That(committedOffset).IsEqualTo(MessagesPerPartition);
        }

        List<string> output = await ReadCommittedOutputAsync(sourceProducer, outputTopic, cts.Token);
        await Assert.That(output).IsEquivalentTo(expected, StringComparer.Ordinal);
    }

    /// <summary>
    /// A record that cannot be read moves the consumer back to that record only. The loop must stop
    /// before it produces output for the earlier records of the batch, or the next transaction skips them.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BatchConsumeTransformProduce_RecordCannotBeRead_NewConsumerProcessesEveryRecord(bool failInFilter)
    {
        const int MessageCount = 4;

        string inputTopic = await KafkaContainer.CreateTestTopicAsync();
        string outputTopic = await KafkaContainer.CreateTestTopicAsync();
        string consumerGroupId = $"eo-read-failure-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // One transaction writes the input, so the first fetch returns every record.
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"eo-read-failure-txn-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.InitTransactionsAsync(cts.Token);

        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            for (int i = 0; i < MessageCount; i++)
            {
                await transaction.ProduceAsync(inputTopic, $"k{i}", $"v{i}", cts.Token);
            }

            await transaction.CommitAsync(cts.Token);
        }

        // The third record fails once, after two records of the same batch were read.
        var failure = new FailOnce("v2"u8.ToArray());
        int readFailures = 0;
        int committed = 0;

        while (committed < MessageCount)
        {
            ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(consumerGroupId)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithOffsetCommitMode(OffsetCommitMode.Manual)
                .WithIsolationLevel(IsolationLevel.ReadCommitted)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory());
            builder = failInFilter
                ? builder.WithRecordFilter(failure)
                : builder.WithValueDeserializer(failure);

            await using IKafkaConsumer<string, string> consumer = await builder.BuildAsync();
            consumer.Subscribe(inputTopic);

            try
            {
                await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync(cts.Token))
                {
                    (int batchCommitted, _) = await TransactionsGuideLoop.ProcessAsync(
                        consumer, producer, batch, outputTopic, cts.Token);
                    committed += batchCommitted;
                    if (committed >= MessageCount)
                    {
                        break;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or RecordDeserializationException)
            {
                readFailures++;
            }
        }

        await Assert.That(readFailures).IsEqualTo(1);

        await using IKafkaProducer<string, string> markerProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        List<string> output = await ReadCommittedOutputAsync(markerProducer, outputTopic, cts.Token);
        await Assert.That(output).IsEquivalentTo(["V0", "V1", "V2", "V3"], StringComparer.Ordinal);
    }

    private async Task<List<string>> ReadCommittedOutputAsync(
        IKafkaProducer<string, string> markerProducer,
        string outputTopic,
        CancellationToken cancellationToken)
    {
        // A marker after the output bounds the read, so a duplicate record cannot go unnoticed.
        const string Marker = "end-of-output";
        await markerProducer.ProduceAsync(outputTopic, Marker, Marker, cancellationToken);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eo-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(outputTopic);

        var output = new List<string>();
        await foreach (ConsumeResult<string, string> message in consumer.ConsumeAsync(cancellationToken))
        {
            if (message.Key == Marker)
            {
                break;
            }

            output.Add(message.Value);
        }

        return output;
    }

    /// <summary>
    /// Fails the first time it reads the given value, as a record filter or as a deserializer.
    /// </summary>
    private sealed class FailOnce(byte[] failingValue) : IConsumerRecordFilter, IDeserializer<string>
    {
        private bool _failed;

        public bool ShouldDeserialize(in ConsumerRecordFilterContext context)
        {
            ThrowOnFirstRead(context.Value.Span);
            return true;
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            ThrowOnFirstRead(data.Span);
            return Serializers.String.Deserialize(data, context);
        }

        private void ThrowOnFirstRead(ReadOnlySpan<byte> value)
        {
            if (!_failed && value.SequenceEqual(failingValue))
            {
                _failed = true;
                throw new IOException("Injected read failure");
            }
        }
    }

    [Test]
    public async Task AbortDuringProcessing_ReadCommittedConsumerSeesOnlyCommitted()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"eo-abort-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // First transaction: abort
        await using (ITransaction<string, string> txn1 = producer.BeginTransaction())
        {
            await txn1.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "aborted-key",
                Value = "aborted-value"
            }, CancellationToken.None);
            await txn1.AbortAsync();
        }

        // Second transaction: commit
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

        // ReadCommitted consumer should only see committed message
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eo-abort-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("committed-key");
        await Assert.That(result.Value.Value).IsEqualTo("committed-value");
    }

    [Test]
    public async Task ZombieFencing_SecondProducerFencesFirst()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"eo-fence-{Guid.NewGuid():N}";

        // First producer with transactional ID — produce and dispose before creating second
        {
            await using IKafkaProducer<string, string> producer1 = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithTransactionalId(txnId)
                .WithAcks(Acks.All)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            await producer1.InitTransactionsAsync();

            await using (ITransaction<string, string> txn = producer1.BeginTransaction())
            {
                await txn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = "p1-key",
                    Value = "p1-value"
                }, CancellationToken.None);
                await txn.CommitAsync();
            }
        }

        // Brief delay to allow Kafka to release the transactional ID
        await Task.Delay(1000).ConfigureAwait(false);

        // Second producer with same transactional ID - fences first
        await using IKafkaProducer<string, string> producer2 = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer2.InitTransactionsAsync();

        // Producer2 should be able to produce successfully
        await using (ITransaction<string, string> txn = producer2.BeginTransaction())
        {
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "p2-key",
                Value = "p2-value"
            }, CancellationToken.None);
            await txn.CommitAsync();
        }

        // Verify both messages are visible
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eo-fence-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 2)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(2);
        await Assert.That(messages.Any(m => m.Key == "p1-key")).IsTrue();
        await Assert.That(messages.Any(m => m.Key == "p2-key")).IsTrue();
    }
}
