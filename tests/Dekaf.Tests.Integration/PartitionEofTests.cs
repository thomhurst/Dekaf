using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for partition EOF (end-of-file) events.
/// Tests verify that EOF events fire correctly when reaching the high watermark.
/// </summary>
[Category("Consumer")]
public class PartitionEofTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Consumer_EnablePartitionEof_FiresEofWhenReachingHighWatermark()
    {
        // Arrange - produce some messages first
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 3 messages
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - create consumer with EnablePartitionEof and consume
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(true)
            .WithQueuedMinMessages(1) // Disable prefetching for predictable EOF timing
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        var eofEvents = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            if (result.IsPartitionEof)
            {
                eofEvents.Add(result);
                break; // We got our EOF event
            }
            else
            {
                messages.Add(result);
            }
        }

        // Assert - should have 3 messages and at least 1 EOF event
        await Assert.That(messages.Count).IsEqualTo(3);
        await Assert.That(eofEvents.Count).IsGreaterThanOrEqualTo(1);

        // Verify EOF event properties
        ConsumeResult<string, string> eofEvent = eofEvents[0];
        await Assert.That(eofEvent.Topic).IsEqualTo(topic);
        await Assert.That(eofEvent.Partition).IsEqualTo(0);
        await Assert.That(eofEvent.IsPartitionEof).IsTrue();
    }

    [Test]
    public async Task Consumer_DisabledPartitionEof_DoesNotFireEofEvents()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        // Act - consumer without EnablePartitionEof (default is false)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(false) // Explicitly disabled
            .WithQueuedMinMessages(1) // Disable prefetching for predictable behavior
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        var eofEvents = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
            {
                if (result.IsPartitionEof)
                {
                    eofEvents.Add(result);
                }
                else
                {
                    messages.Add(result);
                    // After consuming the only message, wait a bit to ensure no EOF comes
                    if (messages.Count >= 1)
                    {
                        // Small delay to allow EOF to be emitted if it was going to be
                        await Task.Delay(2000, cts.Token);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected after timeout
        }

        // Assert - should have message but NO EOF events
        await Assert.That(messages.Count).IsEqualTo(1);
        await Assert.That(eofEvents.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Consumer_EofResetsAfterNewMessages()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce initial message
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-1",
            Value = "value-1"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(true)
            .WithQueuedMinMessages(1) // Disable prefetching for predictable EOF timing
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        int eofCount = 0;
        int messageCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Start consuming in background
        var consumeTask = Task.Run(async () =>
        {
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
            {
                if (result.IsPartitionEof)
                {
                    eofCount++;
                    if (eofCount >= 2)
                    {
                        break; // Got two EOF events
                    }
                }
                else
                {
                    messageCount++;
                }
            }
        });

        // Wait for first EOF (after first message)
        DateTime startTime = DateTime.UtcNow;
        while (eofCount < 1 && DateTime.UtcNow - startTime < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(100);
        }

        // Verify we got first EOF
        if (eofCount < 1)
        {
            cts.Cancel();
            throw new InvalidOperationException("Did not receive first EOF event");
        }

        // Produce another message - this should reset EOF state
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-2",
            Value = "value-2"
        }, CancellationToken.None);

        // Wait for consume task to complete (will exit after second EOF)
        await consumeTask;

        // Assert - should have 2 messages and 2 EOF events (one after each batch)
        await Assert.That(messageCount).IsEqualTo(2);
        await Assert.That(eofCount).IsEqualTo(2);
    }

    [Test]
    public async Task Consumer_EofResetsOnSeek()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 3 messages
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(true)
            .WithQueuedMinMessages(1) // Disable prefetching for predictable EOF timing
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act - consume until EOF
        int eofCount = 0;
        var messages = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            if (result.IsPartitionEof)
            {
                eofCount++;
                if (eofCount == 1)
                {
                    // After first EOF, seek back to beginning
                    consumer.SeekToBeginning(tp);
                }
                else
                {
                    // Got second EOF after replay
                    break;
                }
            }
            else
            {
                messages.Add(result.Value);
            }
        }

        // Assert - should have 6 messages (3 original + 3 replayed) and 2 EOF events
        await Assert.That(messages.Count).IsEqualTo(6);
        await Assert.That(eofCount).IsEqualTo(2);

        // Verify first 3 and last 3 messages are the same (replayed)
        for (int i = 0; i < 3; i++)
        {
            await Assert.That(messages[i]).IsEqualTo(messages[i + 3]);
        }
    }

    [Test]
    public async Task Consumer_EofOnEmptyPartition()
    {
        // Arrange - create a topic with no messages
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(true)
            .WithQueuedMinMessages(1) // Disable prefetching for predictable EOF timing
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act - consume from empty partition
        bool eofReceived = false;
        int messagesReceived = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        try
        {
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
            {
                if (result.IsPartitionEof)
                {
                    eofReceived = true;
                    break;
                }
                else
                {
                    messagesReceived++;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected if EOF never came
        }

        // Assert - should have received EOF with no messages
        await Assert.That(eofReceived).IsTrue();
        await Assert.That(messagesReceived).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumeBatchAsync_EmptyPartition_YieldsEofBatch()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(true)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        var partition = new TopicPartition(topic, 0);
        consumer.Assign(partition);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync(timeout.Token).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ConsumeBatch<string, string> eofBatch = batches.Current;

        await Assert.That(eofBatch.TopicPartition).IsEqualTo(partition);
        await Assert.That(eofBatch.IsPartitionEof).IsTrue();
        await Assert.That(eofBatch.PartitionEofOffset).IsEqualTo(0);
        using ConsumeBatch<string, string>.Enumerator records = eofBatch.GetEnumerator();
        await Assert.That(records.MoveNext()).IsFalse();
    }

    [Test]
    public async Task ConsumeRawBatchAsync_CompactedAwayTailShape_YieldsEofAtHighWatermark()
    {
        // DeleteRecords deterministically creates the same non-zero empty offset range a
        // compacted-away tail exposes, without depending on the asynchronous log cleaner.
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .WithAcks(Acks.All)
                         .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                         .BuildAsync())
        {
            for (int i = 0; i < 3; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = "same-key",
                    Value = $"value-{i}"
                }, CancellationToken.None);
            }
        }

        var partition = new TopicPartition(topic, 0);
        await using (IAdminClient admin = Kafka.CreateAdminClient()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                         .Build())
        {
            IReadOnlyDictionary<TopicPartition, long> deleted = await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long>
            {
                [partition] = 3
            });
            await Assert.That(deleted[partition]).IsGreaterThanOrEqualTo(3);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(true)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(partition);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync(timeout.Token).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ConsumeRawBatch eofBatch = batches.Current;

        await Assert.That(eofBatch.TopicPartition).IsEqualTo(partition);
        await Assert.That(eofBatch.IsPartitionEof).IsTrue();
        await Assert.That(eofBatch.PartitionEofOffset).IsEqualTo(3);
        using ConsumeRawBatch.Enumerator records = eofBatch.GetEnumerator();
        await Assert.That(records.MoveNext()).IsFalse();
    }

    [Test]
    public async Task Consumer_EofWithMultiplePartitions()
    {
        // Arrange - create a topic with multiple partitions
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce to each partition
        for (int partition = 0; partition < 3; partition++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-p{partition}",
                Value = $"value-p{partition}",
                Partition = partition
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(true)
            .WithQueuedMinMessages(1) // Disable prefetching for predictable EOF timing
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Assign all 3 partitions
        consumer.Assign(
            new TopicPartition(topic, 0),
            new TopicPartition(topic, 1),
            new TopicPartition(topic, 2));

        // Act - consume until we get EOF for all 3 partitions
        var eofPartitions = new HashSet<int>();
        int messageCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            if (result.IsPartitionEof)
            {
                eofPartitions.Add(result.Partition);
                if (eofPartitions.Count >= 3)
                {
                    break; // Got EOF for all partitions
                }
            }
            else
            {
                messageCount++;
            }
        }

        // Assert - should have 3 messages and EOF for each partition
        await Assert.That(messageCount).IsEqualTo(3);
        await Assert.That(eofPartitions.Count).IsEqualTo(3);
        await Assert.That(eofPartitions).Contains(0);
        await Assert.That(eofPartitions).Contains(1);
        await Assert.That(eofPartitions).Contains(2);
    }

    [Test]
    public async Task Consumer_EofWithPrefetchingEnabled_FiresEofCorrectly()
    {
        // This test verifies EOF events work correctly with the default prefetching behavior
        // (QueuedMinMessages = 100000). Unlike other EOF tests that disable prefetching,
        // this uses the default settings to ensure EOF works in the common case.

        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce a few messages
        const int MessageCount = 5;
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - consumer with default prefetching (does NOT call WithQueuedMinMessages)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithPartitionEof(true)
            // Intentionally NOT calling WithQueuedMinMessages to test default behavior
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<string>();
        bool eofReceived = false;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            if (result.IsPartitionEof)
            {
                eofReceived = true;
                break;
            }
            else
            {
                messages.Add(result.Value);
            }
        }

        // Assert - should have all messages and received EOF
        await Assert.That(messages.Count).IsEqualTo(MessageCount);
        await Assert.That(eofReceived).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Consumer_SlowerThanPrefetch_FiresEofAfterThePartitionsLastRecord(bool rawBatches)
    {
        // Arrange - more records than one fetch, produced before the consumer starts, so
        // prefetch reaches the end of each partition while most records are still buffered.
        const int Partitions = 3;
        const long RecordsPerPartition = 5000;
        string topic = await KafkaContainer.CreateTestTopicAsync(Partitions);

        await using (IKafkaProducer<byte[], byte[]> producer = await Kafka.CreateProducer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            byte[] value = new byte[1024];
            for (int p = 0; p < Partitions; p++)
            {
                for (int i = 0; i < RecordsPerPartition; i++)
                {
                    await producer.FireAsync(new ProducerMessage<byte[], byte[]> { Topic = topic, Partition = p, Value = value });
                }
            }

            await producer.FlushAsync();
        }

        // Act - a consumer slower than its prefetch, with the default prefetch settings
        await using IKafkaConsumer<byte[], byte[]> consumer = await Kafka.CreateConsumer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithPartitionEof(true)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();
        consumer.Partitions.IncrementalAssign(
            Enumerable.Range(0, Partitions).Select(p => new TopicPartitionOffset(topic, p, 0)));

        long[] delivered = new long[Partitions];
        long[] deliveredAtEof = [-1, -1, -1];
        long[] eofOffsets = [-1, -1, -1];
        bool prefetchLeads = false;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        if (rawBatches)
        {
            await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(cts.Token))
            {
                if (batch.IsPartitionEof)
                {
                    RecordEof(batch.Partition, batch.PartitionEofOffset!.Value);
                }
                else
                {
                    foreach (ConsumeRawRecord record in batch)
                    {
                        delivered[batch.Partition]++;
                    }

                    await WaitForPrefetchLeadOnceAsync();
                }

                if (deliveredAtEof.All(static d => d >= 0))
                {
                    break;
                }
            }
        }
        else
        {
            await foreach (ConsumeResult<byte[], byte[]> result in consumer.ConsumeAsync(cts.Token))
            {
                if (result.IsPartitionEof)
                {
                    RecordEof(result.Partition, result.Offset);
                }
                else
                {
                    delivered[result.Partition]++;
                    await WaitForPrefetchLeadOnceAsync();
                }

                if (deliveredAtEof.All(static d => d >= 0))
                {
                    break;
                }
            }
        }

        // Assert - each partition's EOF came after all of its records, at its end
        await Assert.That(eofOffsets).IsEquivalentTo([RecordsPerPartition, RecordsPerPartition, RecordsPerPartition], EqualityComparer<long>.Default);
        await Assert.That(deliveredAtEof).IsEquivalentTo([RecordsPerPartition, RecordsPerPartition, RecordsPerPartition], EqualityComparer<long>.Default);

        void RecordEof(int partition, long offset)
        {
            if (deliveredAtEof[partition] < 0)
            {
                deliveredAtEof[partition] = delivered[partition];
                eofOffsets[partition] = offset;
            }
        }

        // After the first delivery, wait until prefetch has reported every partition's EOF. The
        // consumer has taken only its first records, so each EOF is queued ahead of buffered
        // records: the case this test guards, established rather than left to timing.
        async Task WaitForPrefetchLeadOnceAsync()
        {
            if (prefetchLeads)
            {
                return;
            }

            var queuedEofs = (ConcurrentQueue<(TopicPartition Partition, long Offset)>)typeof(KafkaConsumer<byte[], byte[]>)
                .GetField("_pendingEofEvents", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(consumer)!;
            while (queuedEofs.Select(static e => e.Partition.Partition).Distinct().Count() < Partitions)
            {
                await Task.Delay(10, cts.Token);
            }

            prefetchLeads = true;
        }
    }

    [Test]
    public async Task Consumer_ReadCommitted_FiresEofAtLastStableOffsetWhileTransactionIsOpen()
    {
        // Arrange - 3 committed records, then an open transaction holds the LSO at 3 while the
        // high watermark moves past it (#3813).
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = 0,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        await using IKafkaProducer<string, string> transactionalProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"eof-open-txn-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await transactionalProducer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = transactionalProducer.BeginTransaction();
        for (int i = 0; i < 2; i++)
        {
            await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = 0,
                Key = $"open-{i}",
                Value = $"open-{i}"
            }, CancellationToken.None);
        }

        try
        {
            // Act
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("test-consumer")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithIsolationLevel(IsolationLevel.ReadCommitted)
                .WithPartitionEof(true)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            var tp = new TopicPartition(topic, 0);
            consumer.Assign(tp);

            var messages = new List<string>();
            ConsumeResult<string, string>? eofEvent = null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
            {
                if (result.IsPartitionEof)
                {
                    eofEvent = result;
                    break;
                }

                messages.Add(result.Value);
            }

            // Assert - every committed record, then EOF at the LSO while the transaction is open
            await Assert.That(messages).IsEquivalentTo(["value-0", "value-1", "value-2"], StringComparer.Ordinal);
            await Assert.That(eofEvent).IsNotNull();
            await Assert.That(eofEvent!.Value.Offset).IsEqualTo(3);
        }
        finally
        {
            await transaction.AbortAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Consumer_ReadCommitted_FiresEofAfterACommitMarkerThatFollowsTheLastRecord(bool rawBatches)
    {
        // Arrange - a committed transaction ends the partition: its commit marker sits at offset
        // 3, after the last record, so the end is 4. The consumer reaches 4 only by passing the
        // marker, and its EOF is held until it does.
        const int RecordCount = 3;
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> transactionalProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTransactionalId($"eof-commit-tail-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await transactionalProducer.InitTransactionsAsync();
        await using (ITransaction<string, string> transaction = transactionalProducer.BeginTransaction())
        {
            for (int i = 0; i < RecordCount; i++)
            {
                await transaction.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = $"key-{i}",
                    Value = $"value-{i}"
                }, CancellationToken.None);
            }

            await transaction.CommitAsync();
        }

        // Act
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithPartitionEof(true)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();
        consumer.Assign(new TopicPartition(topic, 0));

        var offsets = new List<long>();
        long? eofOffset = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            if (rawBatches)
            {
                await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(cts.Token))
                {
                    if (batch.IsPartitionEof)
                    {
                        eofOffset = batch.PartitionEofOffset;
                        break;
                    }

                    foreach (ConsumeRawRecord record in batch)
                    {
                        offsets.Add(record.Offset);
                    }
                }
            }
            else
            {
                await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
                {
                    if (result.IsPartitionEof)
                    {
                        eofOffset = result.Offset;
                        break;
                    }

                    offsets.Add(result.Offset);
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        // Assert - every record, then the EOF past the commit marker, not a hang
        await Assert.That(offsets).IsEquivalentTo([0L, 1L, 2L], EqualityComparer<long>.Default);
        await Assert.That(eofOffset).IsEqualTo(RecordCount + 1L);
    }
}
