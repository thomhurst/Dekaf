using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Integration tests for transaction edge cases beyond basic commit/abort.
/// Covers multi-partition atomicity, isolation level differences,
/// sequential transaction ordering, and consume-transform-produce failure scenarios.
/// </summary>
[Category("Transaction")]
public sealed class TransactionEdgeCaseTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task MultiPartition_Commit_AllPartitionsVisible()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string txnId = $"txn-multi-partition-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Act - produce to all 3 partitions in a single transaction
        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            for (int p = 0; p < 3; p++)
            {
                await txn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-p{p}",
                    Value = $"value-p{p}",
                    Partition = p
                }, CancellationToken.None);
            }

            await txn.CommitAsync();
        }

        // Assert - ReadCommitted consumer sees all 3 messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 3)
            {
                break;
            }
        }

        await Assert.That(messages.Count).IsEqualTo(3);

        var partitions = messages.Select(m => m.Partition).Distinct().OrderBy(p => p).ToList();
        int[] expectedPartitions = [0, 1, 2];
        await Assert.That(partitions).IsEquivalentTo(expectedPartitions, EqualityComparer<int>.Default);
    }

    [Test]
    public async Task MultiPartition_Abort_NoPartitionsVisible()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string txnId = $"txn-multi-abort-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Abort transaction with messages on all partitions
        await using (ITransaction<string, string> txn = producer.BeginTransaction())
        {
            for (int p = 0; p < 3; p++)
            {
                await txn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-aborted-p{p}",
                    Value = $"value-aborted-p{p}",
                    Partition = p
                }, CancellationToken.None);
            }

            await txn.AbortAsync();
        }

        // Produce one committed message to verify consumer works
        await using (ITransaction<string, string> txn2 = producer.BeginTransaction())
        {
            await txn2.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "committed",
                Value = "committed-value",
                Partition = 0
            }, CancellationToken.None);
            await txn2.CommitAsync();
        }

        // Assert - only the committed message visible
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("committed");
    }

    [Test]
    public async Task ReadUncommitted_SeesAllMessages_IncludingAborted()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-read-uncommitted-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Aborted transaction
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

        // Committed transaction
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

        // Act - ReadUncommitted consumer should see both
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-ru-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadUncommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 2)
            {
                break;
            }
        }

        // Assert - ReadUncommitted sees both aborted and committed messages
        await Assert.That(messages.Count).IsEqualTo(2);
    }

    [Test]
    public async Task SequentialTransactions_OffsetsMonotonic()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-sequential-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Act - run 5 sequential transactions
        var offsets = new List<long>();
        for (int i = 0; i < 5; i++)
        {
            await using ITransaction<string, string> txn = producer.BeginTransaction();
            RecordMetadata metadata = await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"seq-key-{i}",
                Value = $"seq-value-{i}"
            }, CancellationToken.None);
            await txn.CommitAsync();
            offsets.Add(metadata.Offset);
        }

        // Assert - offsets should be monotonically increasing
        for (int i = 1; i < offsets.Count; i++)
        {
            await Assert.That(offsets[i]).IsGreaterThan(offsets[i - 1]);
        }

        // Verify all visible via ReadCommitted
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-seq-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 5)
            {
                break;
            }
        }

        await Assert.That(messages.Count).IsEqualTo(5);

        // Verify ordering
        for (int i = 0; i < 5; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"seq-value-{i}");
        }
    }

    [Test]
    public async Task ConsumeTransformProduce_AbortMidTransaction_OutputTopicEmpty()
    {
        // Arrange
        string inputTopic = await KafkaContainer.CreateTestTopicAsync();
        string outputTopic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"txn-ctp-abort-{Guid.NewGuid():N}";
        string txnId = $"txn-ctp-abort-{Guid.NewGuid():N}";

        // Produce input messages
        await using IKafkaProducer<string, string> sourceProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 3; i++)
        {
            await sourceProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = inputTopic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - consume-transform-produce, but abort after producing to output
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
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
        consumer.Subscribe(inputTopic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        int processedCount = 0;

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            await using ITransaction<string, string> txn = txnProducer.BeginTransaction();

            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = outputTopic,
                Key = msg.Key,
                Value = $"transformed-{msg.Value}"
            }, CancellationToken.None);

            // Simulate failure — abort instead of commit
            await txn.AbortAsync();

            processedCount++;
            if (processedCount >= 3)
            {
                break;
            }
        }

        // Assert - output topic should have no committed messages
        await using IKafkaConsumer<string, string> outputConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-ctp-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        outputConsumer.Subscribe(outputTopic);

        using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ConsumeResult<string, string>? result = await outputConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), verifyCts.Token);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task TransactionWithConsumerOffsets_AtomicCommit()
    {
        // Arrange
        string inputTopic = await KafkaContainer.CreateTestTopicAsync();
        string outputTopic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"txn-atomic-offset-{Guid.NewGuid():N}";
        string txnId = $"txn-atomic-offset-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> sourceProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await sourceProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = inputTopic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - consume-transform-produce with SendOffsetsToTransaction
        // Use a block scope so consumer is disposed before the resume consumer joins the same group.
        // Without this, the resume consumer triggers a rebalance with the still-active first consumer,
        // which can timeout on slow CI runners.
        {
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(groupId)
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
            consumer.Subscribe(inputTopic);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            int processedCount = 0;

            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                await using ITransaction<string, string> txn = txnProducer.BeginTransaction();

                await txn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = outputTopic,
                    Key = msg.Key,
                    Value = $"processed-{msg.Value}"
                }, CancellationToken.None);

                // Atomically commit offsets as part of the transaction
                TopicPartitionOffset[] offsets = new[] { new TopicPartitionOffset(msg.Topic, msg.Partition, msg.Offset + 1) };
                await txn.SendOffsetsToTransactionAsync(offsets, groupId);
                await txn.CommitAsync();

                processedCount++;
                if (processedCount >= 5)
                {
                    break;
                }
            }
        }

        // Assert - output has all 5 transformed messages
        await using IKafkaConsumer<string, string> outputConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-out-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        outputConsumer.Subscribe(outputTopic);

        var outputMessages = new List<ConsumeResult<string, string>>();
        using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        await foreach (ConsumeResult<string, string> msg in outputConsumer.ConsumeAsync(verifyCts.Token))
        {
            outputMessages.Add(msg);
            if (outputMessages.Count >= 5)
            {
                break;
            }
        }

        await Assert.That(outputMessages.Count).IsEqualTo(5);

        for (int i = 0; i < 5; i++)
        {
            ConsumeResult<string, string> msg = outputMessages.First(m => m.Key == $"key-{i}");
            await Assert.That(msg.Value).IsEqualTo($"processed-value-{i}");
        }

        // Verify committed offset - new consumer with same group should start from offset 5.
        // The first consumer was disposed above, so this consumer joins a clean group without
        // triggering a rebalance with an existing member.
        await using IKafkaConsumer<string, string> resumeConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        resumeConsumer.Subscribe(inputTopic);

        // Use generous timeouts for CI runners where group coordination can be slow
        using var resumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        ConsumeResult<string, string>? resumeResult = await resumeConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), resumeCts.Token);

        // Should be null — all messages already consumed and committed
        await Assert.That(resumeResult).IsNull();
    }

    [Test]
    public async Task MixedCommitAndAbort_OnlyCommittedVisible()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"txn-mixed-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Act - alternating commit/abort
        for (int i = 0; i < 6; i++)
        {
            await using ITransaction<string, string> txn = producer.BeginTransaction();

            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);

            if (i % 2 == 0)
            {
                await txn.CommitAsync(); // Commit even indices: 0, 2, 4
            }
            else
            {
                await txn.AbortAsync(); // Abort odd indices: 1, 3, 5
            }
        }

        // Assert - only committed messages visible
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"txn-mixed-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Collect messages until timeout — don't break at a specific count
        // because transaction markers affect offset positions
        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        try
        {
            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                messages.Add(msg);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected — consume until timeout
        }

        // Should only have even-indexed messages (committed: 0, 2, 4)
        await Assert.That(messages.Count).IsEqualTo(3);

        var keys = messages.Select(m => m.Key!).OrderBy(k => k).ToList();
        string[] expectedKeys = ["key-0", "key-2", "key-4"];
        await Assert.That(keys).IsEquivalentTo(expectedKeys, StringComparer.Ordinal);
    }
}
