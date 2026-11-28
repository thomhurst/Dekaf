using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Advanced edge case tests for exactly-once semantics (EOS).
/// Covers transactional offset commit atomicity, read-committed consistent snapshots,
/// multi-producer isolation, epoch bumping/fencing, and consume-transform-produce patterns.
/// </summary>
[Category("Transaction")]
public sealed class ExactlyOnceSemanticsTests(KafkaTestContainer kafka) : TransactionalKafkaIntegrationTest(kafka)
{
    [Test]
    public async Task TransactionOffsetCommit_Atomicity_OffsetsAndMessagesCommittedTogether()
    {
        // Arrange: Set up input and output topics, produce seed messages
        string inputTopic = await KafkaContainer.CreateTestTopicAsync();
        string outputTopic = await KafkaContainer.CreateTestTopicAsync();
        string consumerGroupId = $"eos-atomic-group-{Guid.NewGuid():N}";
        string txnId = $"eos-atomic-txn-{Guid.NewGuid():N}";
        const int messageCount = 3;

        await using IKafkaProducer<string, string> seedProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < messageCount; i++)
        {
            await seedProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = inputTopic,
                Key = $"atomic-key-{i}",
                Value = $"atomic-value-{i}"
            }, CancellationToken.None);
        }

        // Act: Consume-transform-produce with SendOffsetsToTransaction
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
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
        consumer.Subscribe(inputTopic);

        int processedCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            await using ITransaction<string, string> txn = txnProducer.BeginTransaction();

            // Produce transformed message to output topic
            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = outputTopic,
                Key = msg.Key,
                Value = $"transformed-{msg.Value}"
            }, CancellationToken.None);

            // Atomically commit consumer offsets as part of the transaction
            TopicPartitionOffset[] offsets = new[] { new TopicPartitionOffset(msg.Topic, msg.Partition, msg.Offset + 1) };
            ConsumerGroupMetadata groupMetadata = consumer.ConsumerGroupMetadata
                ?? throw new InvalidOperationException("Consumer group metadata was unavailable after assignment.");
            await txn.SendOffsetsToTransactionAsync(offsets, groupMetadata);
            await txn.CommitAsync();

            processedCount++;
            if (processedCount >= messageCount)
            {
                break;
            }
        }

        // Assert: Verify output topic has all transformed messages
        await using IKafkaConsumer<string, string> outputConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eos-atomic-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        outputConsumer.Subscribe(outputTopic);

        var outputMessages = new List<ConsumeResult<string, string>>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in outputConsumer.ConsumeAsync(cts2.Token))
        {
            outputMessages.Add(msg);
            if (outputMessages.Count >= messageCount)
            {
                break;
            }
        }

        await Assert.That(outputMessages).Count().IsEqualTo(messageCount);

        for (int i = 0; i < messageCount; i++)
        {
            ConsumeResult<string, string> msg = outputMessages.First(m => m.Key == $"atomic-key-{i}");
            await Assert.That(msg.Value).IsEqualTo($"transformed-atomic-value-{i}");
        }

        // Assert: Verify consumer offsets were committed atomically --
        // a new consumer with the same group should have no messages left to consume.
        // Use generous timeouts — consumer group rebalance can take 30+ seconds on slow CI.
        await using IKafkaConsumer<string, string> resumeConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(consumerGroupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        resumeConsumer.Subscribe(inputTopic);

        using var resumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? resumeResult = await resumeConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), resumeCts.Token);

        // Should be null because all offsets were atomically committed with the transaction
        await Assert.That(resumeResult).IsNull();
    }

    [Test]
    public async Task TransactionOffsetCommit_StaleGroupMetadata_AbortsAndProducerContinues()
    {
        string inputTopic = await KafkaContainer.CreateTestTopicAsync();
        string consumerGroupId = $"eos-stale-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> seedProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await seedProducer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = inputTopic,
            Key = "stale-key",
            Value = "stale-value"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(consumerGroupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        await using IKafkaProducer<string, string> txnProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"eos-stale-txn-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await txnProducer.InitTransactionsAsync();
        consumer.Subscribe(inputTopic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string> msg = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token)
            ?? throw new InvalidOperationException("The seed message was not consumed.");
        ConsumerGroupMetadata groupMetadata = consumer.ConsumerGroupMetadata
            ?? throw new InvalidOperationException("Consumer group metadata was unavailable after assignment.");
        TopicPartitionOffset[] offsets = new[] { new TopicPartitionOffset(msg.Topic, msg.Partition, msg.Offset + 1) };

        // The group metadata a member holds after the group moved on without it: the coordinator
        // rejects it as ILLEGAL_GENERATION (classic group, or a consumer group before v6) or
        // STALE_MEMBER_EPOCH (consumer group from v6). Either way only the transaction is lost.
        var staleGroupMetadata = new ConsumerGroupMetadata
        {
            GroupId = groupMetadata.GroupId,
            GenerationId = groupMetadata.GenerationId + 1,
            MemberId = groupMetadata.MemberId,
            GroupInstanceId = groupMetadata.GroupInstanceId
        };

        await using (ITransaction<string, string> failed = txnProducer.BeginTransaction())
        {
            Errors.AbortableTransactionException? exception = await Assert.That(() => failed.SendOffsetsToTransactionAsync(offsets, staleGroupMetadata).AsTask())
                .Throws<Errors.AbortableTransactionException>();
            await Assert.That(exception!.ErrorCode is Protocol.ErrorCode.IllegalGeneration
                or Protocol.ErrorCode.StaleMemberEpoch).IsTrue();
            await failed.AbortAsync();
        }

        await using (ITransaction<string, string> next = txnProducer.BeginTransaction())
        {
            await next.SendOffsetsToTransactionAsync(offsets, groupMetadata);
            await next.CommitAsync();
        }

        // The COMMIT marker reaches __consumer_offsets after EndTxn returns, and a plain OffsetFetch
        // omits the offset until it lands, so ask the broker for the stable offset instead.
        var partition = new TopicPartition(msg.Topic, msg.Partition);
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> committed = await admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec>
            {
                [consumerGroupId] = new() { TopicPartitions = [partition] }
            },
            new ListConsumerGroupOffsetsOptions { RequireStable = true },
            cts.Token);
        await Assert.That(committed[consumerGroupId].Offsets[partition].Offset?.Offset).IsEqualTo(msg.Offset + 1);
    }

    [Test]
    public async Task ReadCommitted_ConsistentSnapshot_NoPartialTransactions()
    {
        // Arrange: Produce multiple messages in a single transaction across the same topic.
        // A ReadCommitted consumer must never see a subset of a committed transaction's messages.
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId = $"eos-consistent-{Guid.NewGuid():N}";
        const int messagesPerTxn = 5;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.InitTransactionsAsync();

        // Produce batch 1: committed transaction with 5 messages
        await using (ITransaction<string, string> txn1 = producer.BeginTransaction())
        {
            for (int i = 0; i < messagesPerTxn; i++)
            {
                await txn1.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"committed-batch-key-{i}",
                    Value = $"committed-batch-value-{i}"
                }, CancellationToken.None);
            }

            await txn1.CommitAsync();
        }

        // Produce batch 2: aborted transaction with 3 messages (should be invisible)
        await using (ITransaction<string, string> txn2 = producer.BeginTransaction())
        {
            for (int i = 0; i < 3; i++)
            {
                await txn2.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"aborted-key-{i}",
                    Value = $"aborted-value-{i}"
                }, CancellationToken.None);
            }

            await txn2.AbortAsync();
        }

        // Produce batch 3: another committed transaction with 2 messages
        await using (ITransaction<string, string> txn3 = producer.BeginTransaction())
        {
            for (int i = 0; i < 2; i++)
            {
                await txn3.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"committed2-key-{i}",
                    Value = $"committed2-value-{i}"
                }, CancellationToken.None);
            }

            await txn3.CommitAsync();
        }

        // Act: ReadCommitted consumer reads all available messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eos-consistent-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        const int expectedCommittedCount = messagesPerTxn + 2; // 5 from batch 1 + 2 from batch 3
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= expectedCommittedCount)
            {
                break;
            }
        }

        // Assert: Should see exactly 7 committed messages (5 from batch 1 + 2 from batch 3)
        // None of the 3 aborted messages should be visible
        await Assert.That(messages).Count().IsEqualTo(messagesPerTxn + 2);

        // Verify batch 1 is complete (no partial transaction)
        var batch1Messages = messages.Where(m => m.Key!.StartsWith("committed-batch-key-", StringComparison.Ordinal)).ToList();
        await Assert.That(batch1Messages).Count().IsEqualTo(messagesPerTxn);

        // Verify batch 3 is complete
        var batch3Messages = messages.Where(m => m.Key!.StartsWith("committed2-key-", StringComparison.Ordinal)).ToList();
        await Assert.That(batch3Messages).Count().IsEqualTo(2);

        // Verify no aborted messages leaked through
        var abortedMessages = messages.Where(m => m.Key!.StartsWith("aborted-key-", StringComparison.Ordinal)).ToList();
        await Assert.That(abortedMessages).Count().IsEqualTo(0);
    }

    [Test]
    public async Task MultipleTransactionalProducers_SamePartition_IsolatedCorrectly()
    {
        // Arrange: Two independent transactional producers writing to the same topic/partition.
        // Each producer's transaction should be isolated -- committing one does not affect the other.
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string txnId1 = $"eos-iso-producer1-{Guid.NewGuid():N}";
        string txnId2 = $"eos-iso-producer2-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer1 = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId1)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaProducer<string, string> producer2 = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(txnId2)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer1.InitTransactionsAsync();
        await producer2.InitTransactionsAsync();

        // Act: Producer1 commits, Producer2 aborts -- both writing to same partition
        await using (ITransaction<string, string> txn1 = producer1.BeginTransaction())
        {
            for (int i = 0; i < 3; i++)
            {
                await txn1.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p1-key-{i}",
                    Value = $"p1-committed-{i}",
                    Partition = 0
                }, CancellationToken.None);
            }

            await txn1.CommitAsync();
        }

        await using (ITransaction<string, string> txn2 = producer2.BeginTransaction())
        {
            for (int i = 0; i < 3; i++)
            {
                await txn2.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p2-key-{i}",
                    Value = $"p2-aborted-{i}",
                    Partition = 0
                }, CancellationToken.None);
            }

            await txn2.AbortAsync();
        }

        // Then Producer2 commits a separate batch
        await using (ITransaction<string, string> txn2b = producer2.BeginTransaction())
        {
            for (int i = 0; i < 2; i++)
            {
                await txn2b.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p2-committed-key-{i}",
                    Value = $"p2-committed-{i}",
                    Partition = 0
                }, CancellationToken.None);
            }

            await txn2b.CommitAsync();
        }

        // Assert: ReadCommitted consumer sees only committed messages from both producers
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eos-iso-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        const int expectedCommittedCount = 5; // 3 from producer1 commit + 2 from producer2 second commit
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= expectedCommittedCount)
            {
                break;
            }
        }

        // Should see 3 from producer1 commit + 2 from producer2 second commit = 5 total
        await Assert.That(messages).Count().IsEqualTo(5);

        // Verify producer1's committed messages
        var p1Messages = messages.Where(m => m.Key!.StartsWith("p1-key-", StringComparison.Ordinal)).ToList();
        await Assert.That(p1Messages).Count().IsEqualTo(3);

        // Verify producer2's aborted messages are NOT present
        var p2AbortedMessages = messages.Where(m => m.Value!.StartsWith("p2-aborted-", StringComparison.Ordinal)).ToList();
        await Assert.That(p2AbortedMessages).Count().IsEqualTo(0);

        // Verify producer2's committed messages ARE present
        var p2CommittedMessages = messages.Where(m => m.Key!.StartsWith("p2-committed-key-", StringComparison.Ordinal)).ToList();
        await Assert.That(p2CommittedMessages).Count().IsEqualTo(2);
    }

    [Test]
    public async Task EpochBump_AfterProducerRestart_OldProducerFenced()
    {
        // Arrange: Create a transactional producer, use it, dispose it, then create a new one
        // with the same transactional.id. The new producer should fence the old one's epoch
        // and be able to produce successfully.
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string sharedTxnId = $"eos-fence-{Guid.NewGuid():N}";

        // First producer epoch: produce and commit
        {
            await using IKafkaProducer<string, string> producer1 = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithTransactionalId(sharedTxnId)
                .WithAcks(Acks.All)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            await producer1.InitTransactionsAsync();

            await using (ITransaction<string, string> txn = producer1.BeginTransaction())
            {
                await txn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = "epoch1-key",
                    Value = "epoch1-value"
                }, CancellationToken.None);
                await txn.CommitAsync();
            }
        }

        // Allow Kafka to release the transactional.id. The broker holds a lock on the
        // transactional.id for a short period after a producer disconnects; without this
        // delay, InitTransactionsAsync on the next producer can fail with a concurrent
        // transactions error. 2 seconds provides margin for CI environments under load.
        await Task.Delay(2000);

        // Second producer with same transactional.id -- bumps epoch, fencing first producer
        await using IKafkaProducer<string, string> producer2 = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(sharedTxnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer2.InitTransactionsAsync();

        // The second producer should successfully produce after fencing the first
        await using (ITransaction<string, string> txn2 = producer2.BeginTransaction())
        {
            await txn2.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "epoch2-key",
                Value = "epoch2-value"
            }, CancellationToken.None);
            await txn2.CommitAsync();
        }

        // Third producer with same transactional.id -- bumps epoch again
        // (while producer2 is still alive but idle)
        await using IKafkaProducer<string, string> producer3 = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId(sharedTxnId)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer3.InitTransactionsAsync();

        await using (ITransaction<string, string> txn3 = producer3.BeginTransaction())
        {
            await txn3.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "epoch3-key",
                Value = "epoch3-value"
            }, CancellationToken.None);
            await txn3.CommitAsync();
        }

        // Assert: All three committed messages should be visible
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eos-fence-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 3)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(3);

        bool hasEpoch1 = messages.Any(m => m.Key == "epoch1-key" && m.Value == "epoch1-value");
        bool hasEpoch2 = messages.Any(m => m.Key == "epoch2-key" && m.Value == "epoch2-value");
        bool hasEpoch3 = messages.Any(m => m.Key == "epoch3-key" && m.Value == "epoch3-value");

        await Assert.That(hasEpoch1).IsTrue();
        await Assert.That(hasEpoch2).IsTrue();
        await Assert.That(hasEpoch3).IsTrue();
    }

    [Test]
    public async Task ConsumeTransformProduce_WithExactlyOnce_NoDuplicates()
    {
        // Arrange: Full consume-transform-produce pipeline with exactly-once guarantees.
        // Verifies that even when processing multiple messages, each is transformed exactly once
        // and the output topic contains no duplicates.
        string inputTopic = await KafkaContainer.CreateTestTopicAsync();
        string outputTopic = await KafkaContainer.CreateTestTopicAsync();
        string consumerGroupId = $"eos-ctp-nodup-group-{Guid.NewGuid():N}";
        string txnId = $"eos-ctp-nodup-txn-{Guid.NewGuid():N}";
        const int messageCount = 10;

        // Produce input messages with unique identifiers
        await using IKafkaProducer<string, string> seedProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < messageCount; i++)
        {
            await seedProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = inputTopic,
                Key = $"input-{i}",
                Value = $"payload-{i}"
            }, CancellationToken.None);
        }

        // Act: Consume-transform-produce with per-message transactions and offset commits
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

            // Transform: uppercase the value
            string transformedValue = msg.Value.ToUpperInvariant();

            await txn.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = outputTopic,
                Key = msg.Key,
                Value = transformedValue
            }, CancellationToken.None);

            // Commit consumer offset atomically with the produced message
            TopicPartitionOffset[] offsets = new[] { new TopicPartitionOffset(msg.Topic, msg.Partition, msg.Offset + 1) };
            await txn.SendOffsetsToTransactionAsync(offsets, consumerGroupId);
            await txn.CommitAsync();

            processedCount++;
            if (processedCount >= messageCount)
            {
                break;
            }
        }

        // Assert: Verify output topic has exactly the right number of unique transformed messages
        await using IKafkaConsumer<string, string> outputConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"eos-ctp-nodup-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        outputConsumer.Subscribe(outputTopic);

        var outputMessages = new List<ConsumeResult<string, string>>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in outputConsumer.ConsumeAsync(cts2.Token))
        {
            outputMessages.Add(msg);
            if (outputMessages.Count >= messageCount)
            {
                break;
            }
        }

        // Exactly messageCount messages -- no duplicates, no missing
        await Assert.That(outputMessages).Count().IsEqualTo(messageCount);

        // Verify each message was transformed exactly once
        var uniqueKeys = outputMessages.Select(m => m.Key).Distinct().ToList();
        await Assert.That(uniqueKeys).Count().IsEqualTo(messageCount);

        for (int i = 0; i < messageCount; i++)
        {
            ConsumeResult<string, string> msg = outputMessages.First(m => m.Key == $"input-{i}");
            await Assert.That(msg.Value).IsEqualTo($"PAYLOAD-{i}");
        }

        // Verify no duplicate values
        var uniqueValues = outputMessages.Select(m => m.Value).Distinct().ToList();
        await Assert.That(uniqueValues).Count().IsEqualTo(messageCount);

        // Verify consumer group offsets are committed -- re-reading with same group yields nothing
        await using IKafkaConsumer<string, string> rereadConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(consumerGroupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        rereadConsumer.Subscribe(inputTopic);

        using var rereadCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? rereadResult = await rereadConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), rereadCts.Token);

        await Assert.That(rereadResult).IsNull();
    }

    [Test]
    public async Task PendingTransactionalOffsetCommit_NewOwnerDeliversOtherPartitionsAndResumesAfterCommit()
    {
        // Issue #3796: the previous owner committed offsets for partition 1 inside a transaction
        // that is still open. The next owner must keep delivering partition 0 past its request
        // timeout instead of failing the poll, and pick partition 1 up once the transaction ends.
        string inputTopic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string consumerGroupId = $"eos-unstable-group-{Guid.NewGuid():N}";

        await using (IKafkaProducer<string, string> seedProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            foreach ((int partition, string? value) in new[] { (0, "p0-0"), (1, "p1-0"), (1, "p1-1") })
            {
                await seedProducer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = inputTopic,
                    Partition = partition,
                    Key = value,
                    Value = value
                }, CancellationToken.None);
            }
        }

        await using IKafkaProducer<string, string> txnProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"eos-unstable-txn-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await txnProducer.InitTransactionsAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using ITransaction<string, string> transaction = txnProducer.BeginTransaction();
        await using (IKafkaConsumer<string, string> previousOwner = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(consumerGroupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            previousOwner.Subscribe(inputTopic);
            _ = await previousOwner.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token)
                ?? throw new InvalidOperationException("The previous owner consumed nothing.");
            ConsumerGroupMetadata groupMetadata = previousOwner.ConsumerGroupMetadata
                ?? throw new InvalidOperationException("Consumer group metadata was unavailable after assignment.");
            await transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset(inputTopic, 1, 1)],
                groupMetadata);
        }

        const int requestTimeoutMs = 3_000;
        await using IKafkaConsumer<string, string> nextOwner = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(consumerGroupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithRequestTimeout(TimeSpan.FromMilliseconds(requestTimeoutMs))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        nextOwner.Subscribe(inputTopic);

        ConsumeResult<string, string>? first = await nextOwner.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(first?.Value).IsEqualTo("p0-0");

        // Longer than the request timeout: partition 1 is still unreadable, and polling neither
        // throws nor delivers from it.
        ConsumeResult<string, string>? whileOpen = await nextOwner.ConsumeOneAsync(TimeSpan.FromMilliseconds(2 * requestTimeoutMs), cts.Token);
        await Assert.That(whileOpen).IsNull();

        await transaction.CommitAsync();

        ConsumeResult<string, string>? resumed = await nextOwner.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(resumed?.Partition).IsEqualTo(1);
        await Assert.That(resumed?.Offset).IsEqualTo(1L);
        await Assert.That(resumed?.Value).IsEqualTo("p1-1");
    }
}
