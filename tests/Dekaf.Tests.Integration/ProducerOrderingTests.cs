using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for producer ordering guarantees with max.in.flight.requests.
/// Verifies that idempotent producers with pipelined in-flight requests preserve
/// message ordering under various conditions including high concurrency,
/// multi-partition scenarios, and flush boundaries.
/// </summary>
[Category("Producer")]
public sealed class ProducerOrderingTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task IdempotentProducer_StrictOrdering_Preserved()
    {
        // Produce 100 sequenced messages with idempotence enabled
        // and verify consumption order matches production order exactly
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int messageCount = 100;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-strict-ordering")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce sequentially to guarantee append order
        for (int i = 0; i < messageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "ordering-key",
                Value = $"seq-{i:D4}"
            }, CancellationToken.None);
        }

        // Consume and verify strict ordering
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= messageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(messageCount);

        // Verify strict value ordering
        for (int i = 0; i < messageCount; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"seq-{i:D4}");
        }

        // Verify monotonically increasing offsets
        for (int i = 1; i < messages.Count; i++)
        {
            await Assert.That(messages[i].Offset).IsGreaterThan(messages[i - 1].Offset);
        }
    }

    [Test]
    public async Task IdempotentProducer_HighThroughput_OrderingPreserved()
    {
        // Fire many concurrent produces and verify per-partition ordering is preserved
        // even when multiple in-flight requests are pipelined.

        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int messageCount = 500;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-high-throughput-ordering")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Fire all produces rapidly to stress pipelining
        for (int i = 0; i < messageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "throughput-key",
                Value = $"msg-{i:D4}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Consume and verify ordering
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= messageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(messageCount);

        // With idempotent producer and single partition, all messages should
        // be in the exact order they were submitted, even with concurrent produces
        for (int i = 0; i < messageCount; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"msg-{i:D4}");
        }
    }

    [Test]
    public async Task SinglePartition_OrderingAlwaysPreserved()
    {
        // Verify that messages to a single partition always maintain order
        // even with small batch sizes that force many in-flight batches.

        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int messageCount = 200;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-single-partition-ordering")
            .WithAcks(Acks.All)
            .WithBatchSize(512) // Very small to force many batches in flight
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Fire-and-forget all messages then flush
        for (int i = 0; i < messageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "single-part-key",
                Value = $"ordered-{i:D4}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Consume all and verify strict ordering
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= messageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(messageCount);

        for (int i = 0; i < messageCount; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"ordered-{i:D4}");
        }
    }

    [Test]
    public async Task MultiPartition_PerPartitionOrdering_Preserved()
    {
        // With multiple partitions, verify that ordering is maintained within each partition
        // when messages are produced concurrently across partitions.

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        const int messagesPerPartition = 50;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-partition-ordering")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 4);

        // Produce to all partitions rapidly using explicit partition assignment
        for (int p = 0; p < 4; p++)
        {
            for (int i = 0; i < messagesPerPartition; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p{p}-msg-{i}",
                    Value = $"p{p}-seq-{i:D4}",
                    Partition = p
                }, CancellationToken.None);
            }
        }

        await producer.FlushWithTimeoutAsync();

        // Consume from all partitions using Assign (no consumer group = no rebalance duplicates)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 4).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        for (int p = 0; p < 4; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = 4 * messagesPerPartition + 4; // +4 for warmup (one per partition)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        // Verify per-partition ordering
        for (int p = 0; p < 4; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(messagesPerPartition);

            // Values within each partition must be in sequence order
            for (int i = 0; i < messagesPerPartition; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }

            // Offsets within each partition must be monotonically increasing
            for (int i = 1; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Offset)
                    .IsGreaterThan(partitionMessages[i - 1].Offset);
            }
        }
    }

    [Test]
    public async Task ConcurrentProduces_WithFlush_OrderingPreserved()
    {
        // Multiple concurrent producers writing to the same topic,
        // verify per-key ordering is preserved within each partition
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int producerCount = 3;
        const int messagesPerProducer = 50;

        var allMetadata = new ConcurrentBag<(int ProducerId, int Sequence, RecordMetadata Metadata)>();

        Task[] tasks = Enumerable.Range(0, producerCount).Select(async producerId =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId($"test-concurrent-flush-{producerId}")
                .WithAcks(Acks.All)
                .BuildAsync();

            await producer.WarmUpAllPartitionsAsync(topic, 3);

            for (int i = 0; i < messagesPerProducer; i++)
            {
                // Each producer uses a unique key to guarantee partition assignment
                RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"producer-{producerId}-key",
                    Value = $"producer-{producerId}-seq-{i:D4}"
                }, CancellationToken.None);
                allMetadata.Add((producerId, i, metadata));
            }

            await producer.FlushWithTimeoutAsync();
        }).ToArray();

        await Task.WhenAll(tasks);

        await Assert.That(allMetadata.Count).IsEqualTo(producerCount * messagesPerProducer);

        // Consume all messages using Assign (no consumer group = no rebalance duplicates)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 3).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByKey = new Dictionary<string, List<string>>();
        for (int p = 0; p < producerCount; p++)
        {
            messagesByKey[$"producer-{p}-key"] = [];
        }

        int totalExpected = producerCount * messagesPerProducer;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            if (msg.Key is not null && messagesByKey.TryGetValue(msg.Key, out List<string>? keyMessages))
            {
                keyMessages.Add(msg.Value);
            }

            int total = messagesByKey.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        // Verify per-producer ordering: each producer's messages must appear in sequence
        for (int p = 0; p < producerCount; p++)
        {
            string key = $"producer-{p}-key";
            List<string> values = messagesByKey[key];
            await Assert.That(values).Count().IsEqualTo(messagesPerProducer);

            for (int i = 0; i < messagesPerProducer; i++)
            {
                await Assert.That(values[i]).IsEqualTo($"producer-{p}-seq-{i:D4}");
            }
        }
    }

    [Test]
    public async Task MultiPartition_CoalescedSend_OrderingPreserved()
    {
        // Multiple partitions with small batch size to force many simultaneous batches.
        // Under load, the sender loop drains multiple batches at once and coalesces them into
        // fewer ProduceRequests per broker. Verify per-partition ordering is preserved.
        // Moderate parameters to avoid overwhelming the Testcontainer on CI (#578).

        const int partitionCount = 4;
        const int messagesPerPartition = 200;

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: partitionCount);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-coalesced-ordering")
            .WithAcks(Acks.All)
            .WithBatchSize(1024) // Small to force many batches
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, partitionCount);

        // Fire-and-forget to all partitions rapidly to stress the coalescing path
        for (int p = 0; p < partitionCount; p++)
        {
            for (int i = 0; i < messagesPerPartition; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p{p}-msg-{i}",
                    Value = $"p{p}-seq-{i:D4}",
                    Partition = p
                }, CancellationToken.None);
            }
        }

        await producer.FlushWithTimeoutAsync();

        // Consume from all partitions using Assign (no consumer group = no rebalance duplicates)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, partitionCount).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        for (int p = 0; p < partitionCount; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = partitionCount * (messagesPerPartition + 1); // +1 per partition for warmup
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        int totalConsumed = 0;
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            if (++totalConsumed >= totalExpected)
            {
                break;
            }
        }

        // Verify per-partition ordering
        for (int p = 0; p < partitionCount; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(messagesPerPartition);

            // Values within each partition must be in sequence order
            for (int i = 0; i < messagesPerPartition; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }

            // Offsets within each partition must be monotonically increasing
            for (int i = 1; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Offset)
                    .IsGreaterThan(partitionMessages[i - 1].Offset);
            }
        }
    }

    [Test]
    public async Task DeferredChain_ManyBatchesPerPartition_OrderingPreserved()
    {
        // Regression test: exercises the deferred chain gate-holding path.
        // With tiny batch size (256 bytes) and single partition, most batches are deferred
        // (gate-busy) and must be chained. The gate must be held for the entire chain
        // to prevent the sender loop's next drain from stealing it via non-blocking Wait(0).

        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int messageCount = 1000;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-deferred-chain")
            .WithAcks(Acks.All)
            .WithBatchSize(256) // Tiny: ~10 messages per batch → ~100 batches for 1000 messages
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Fire-and-forget all messages — forces many batches into the same drain
        for (int i = 0; i < messageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "chain-key",
                Value = $"chain-{i:D4}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Consume and verify strict ordering
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= messageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(messageCount);

        for (int i = 0; i < messageCount; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"chain-{i:D4}");
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task AdaptiveWaveCoalescing_CrossPartitionBurst_DeliversThroughRealBroker(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        const int messageCount = 128;
        string value = new string('x', 1_000);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-adaptive-wave-coalescing")
            .WithAcks(Acks.All)
            .WithBatchSize(1_200)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithDeliveryDiagnostics()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.WarmUpAllPartitionsAsync(topic, 4);
        var diagnostics = (IProducerDiagnostics)producer;
        diagnostics.ResetProduceRequestDiagnostics();

        var deliveries = new Task<RecordMetadata>[messageCount];
        for (int i = 0; i < deliveries.Length; i++)
        {
            deliveries[i] = producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = value,
                Partition = i % 4
            }, cancellationToken).AsTask();
        }

        RecordMetadata[] metadata = await Task.WhenAll(deliveries).WaitAsync(cancellationToken);
        await producer.FlushAsync(cancellationToken);
        ProducerDeliveryDiagnosticsSnapshot snapshot = diagnostics.GetDeliveryDiagnosticsSnapshot();

        await Assert.That(metadata.All(static result => result.Offset >= 0)).IsTrue();
        await Assert.That(snapshot.CoalesceWidthHistogram.Any(
                static bucket => bucket.MinimumWidth >= 2 && bucket.RequestCount > 0))
            .IsTrue();
    }

    [Test]
    public async Task MultiDrainCycles_OrderingPreservedAcrossDrains()
    {
        // Regression test: produces in waves to force multiple drain cycles, each with
        // deferred batches. Verifies that deferred chains from one drain don't race with
        // coalesced sends from the next drain on the same partition.

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        const int wavesCount = 5;
        const int messagesPerWave = 200;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-multi-drain")
            .WithAcks(Acks.All)
            .WithBatchSize(512) // Small to create many batches per wave
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 4);

        // Produce in waves with flushes between to create distinct drain cycles
        for (int wave = 0; wave < wavesCount; wave++)
        {
            for (int i = 0; i < messagesPerWave; i++)
            {
                int seq = wave * messagesPerWave + i;
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p{i % 4}-key",
                    Value = $"p{i % 4}-seq-{seq:D4}",
                    Partition = i % 4
                }, CancellationToken.None);
            }

            await producer.FlushWithTimeoutAsync();
        }

        // Consume and verify per-partition ordering using Assign (no consumer group = no rebalance duplicates)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 4).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        for (int p = 0; p < 4; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = wavesCount * messagesPerWave + 4; // +4 for warmup (one per partition)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        // Verify per-partition ordering: offsets must be strictly monotonically increasing
        for (int p = 0; p < 4; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            int expectedCount = wavesCount * messagesPerWave / 4;
            await Assert.That(partitionMessages).Count().IsEqualTo(expectedCount);

            for (int i = 1; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Offset)
                    .IsGreaterThan(partitionMessages[i - 1].Offset);
            }

            // Verify value ordering within each partition
            for (int i = 0; i < partitionMessages.Count; i++)
            {
                int expectedSeq = p + i * 4; // Messages distributed round-robin: p, p+4, p+8, ...
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{expectedSeq:D4}");
            }
        }
    }

    [Test]
    public async Task RapidFireAndForget_WithFlush_OrderingPreserved()
    {
        // Regression test: rapid Send() (fire-and-forget) followed by FlushAsync().
        // With tiny batch size, this creates many deferred batches across multiple drain cycles.
        // Verifies that the flush waits for all deferred chains to complete.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        const int messageCount = 600;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-rapid-fire-forget")
            .WithAcks(Acks.All)
            .WithBatchSize(512)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 2);

        // Fire-and-forget to both partitions rapidly
        for (int i = 0; i < messageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"p{i % 2}-key",
                Value = $"p{i % 2}-seq-{i / 2:D4}",
                Partition = i % 2
            }, CancellationToken.None);
        }

        // Flush must wait for all deferred chains to complete
        await producer.FlushWithTimeoutAsync();

        // Consume and verify ordering using Assign (no consumer group = no rebalance duplicates)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 2).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        messagesByPartition[0] = [];
        messagesByPartition[1] = [];

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= messageCount + 2)
            {
                break; // +2 for warmup (one per partition)
            }
        }

        // Each partition should have exactly half the messages, in order
        for (int p = 0; p < 2; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(messageCount / 2);

            for (int i = 0; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }
        }
    }

    [Test]
    public async Task InterleavedPartitions_DeferredChainsDoNotInterfere()
    {
        // Regression test: interleaved partition access (p0, p1, p0, p1, ...) with tiny
        // batch size creates interleaved deferred chains for both partitions. Verifies that
        // deferred chains for different partitions run independently without cross-interference,
        // and that each partition's chain holds its own gate correctly.

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        const int messagesPerPartition = 400;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-interleaved-deferred")
            .WithAcks(Acks.All)
            .WithBatchSize(256) // Tiny: forces many batches
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 2);

        // Interleave: p0, p1, p0, p1, ... — this creates alternating batches that
        // will be grouped into deferred chains for each partition
        for (int i = 0; i < messagesPerPartition; i++)
        {
            // Partition 0
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "p0-key",
                Value = $"p0-seq-{i:D4}",
                Partition = 0
            }, CancellationToken.None);
            // Partition 1
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "p1-key",
                Value = $"p1-seq-{i:D4}",
                Partition = 1
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Consume and verify per-partition ordering using Assign (no consumer group = no rebalance duplicates)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 2).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        messagesByPartition[0] = [];
        messagesByPartition[1] = [];

        int totalExpected = 2 * messagesPerPartition + 2; // +2 for warmup (one per partition)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        for (int p = 0; p < 2; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(messagesPerPartition);

            for (int i = 0; i < messagesPerPartition; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }
        }
    }

    [Test]
    public async Task HighPartitionCount_CoalescedBrokerGrouping_OrderingPreserved()
    {
        // Stress test: 16 partitions with concurrent produces forces complex broker grouping
        // and many deferred chains. With a single-broker test container, all partitions map
        // to the same broker, creating large coalesced requests.

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 16);
        const int messagesPerPartition = 100;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-high-partition-count")
            .WithAcks(Acks.All)
            .WithBatchSize(512)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 16);

        for (int p = 0; p < 16; p++)
        {
            for (int i = 0; i < messagesPerPartition; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p{p}-msg-{i}",
                    Value = $"p{p}-seq-{i:D4}",
                    Partition = p
                }, CancellationToken.None);
            }
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 16).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        for (int p = 0; p < 16; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = 16 * messagesPerPartition + 16; // +16 for warmup (one per partition)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        for (int p = 0; p < 16; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(messagesPerPartition);

            for (int i = 0; i < messagesPerPartition; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }

            for (int i = 1; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Offset)
                    .IsGreaterThan(partitionMessages[i - 1].Offset);
            }
        }
    }

    [Test]
    public async Task MixedProduceAndSend_SamePartition_OrderingPreserved()
    {
        // Regression test: rapid fire-and-forget with small batch size forces many batches
        // on a single partition, exercising deferred chains with the coalescing path.

        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int messageCount = 300;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-mixed-produce-send")
            .WithAcks(Acks.All)
            .WithBatchSize(512)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < messageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "mixed-key",
                Value = $"mixed-{i:D4}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Consume and verify strict ordering
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= messageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(messageCount);

        for (int i = 0; i < messageCount; i++)
        {
            await Assert.That(messages[i].Value).IsEqualTo($"mixed-{i:D4}");
        }
    }

    /// <summary>
    /// A BufferMemory-backpressured ProduceAsync hands its record to the partition's append
    /// worker. A FireAsync or callback produce for the same partition that follows it must not
    /// reach the broker first (issue #3784).
    /// </summary>
    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BackpressuredProduceAsync_ThenSpanProduce_SamePartition_ConsumedInCallOrder(bool useCallback)
    {
        const int bufferMemory = 65_536;
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using var producer = (KafkaProducer<string, string>)await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-backpressured-mixed-api-order")
            .WithAcks(Acks.All)
            .WithBufferMemory(bufferMemory)
            .WithMaxBlock(TimeSpan.FromSeconds(30))
            .WithLinger(TimeSpan.Zero)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warm metadata so the next ProduceAsync takes the synchronous path and hands off.
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "order-key",
            Value = "warmup",
            Partition = 0
        }, CancellationToken.None);

        RecordAccumulator accumulator = producer.RecordAccumulator;
        var workerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWorker = new ManualResetEventSlim();
        accumulator.BeforeAppendWorkerAppendForTest = () =>
        {
            workerEntered.TrySetResult();
            releaseWorker.Wait(TimeSpan.FromSeconds(30));
        };

        await Assert.That(accumulator.TryReserveMemoryForTest(bufferMemory)).IsTrue();
        bool reservationHeld = true;
        var callbackDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // No BufferMemory left: the record goes to the append worker, which holds it.
            ValueTask<RecordMetadata> first = producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "order-key",
                Value = "first",
                Partition = 0
            }, CancellationToken.None);
            await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var secondMessage = new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "order-key",
                Value = "second",
                Partition = 0
            };
            ValueTask second = useCallback
                ? producer.FireAsync(secondMessage, (_, ex) =>
                {
                    if (ex is null)
                    {
                        callbackDone.TrySetResult();
                    }
                    else
                    {
                        callbackDone.TrySetException(ex);
                    }
                })
                : producer.FireAsync(secondMessage);

            // Before the fix the freed memory admitted the second record here, ahead of the
            // first one that the worker still holds.
            accumulator.ReleaseMemory(bufferMemory);
            reservationHeld = false;
            releaseWorker.Set();

            await second.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            await first.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            await producer.FlushWithTimeoutAsync();
            if (useCallback)
            {
                await callbackDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        finally
        {
            releaseWorker.Set();
            accumulator.BeforeAppendWorkerAppendForTest = null;
            if (reservationHeld)
            {
                accumulator.ReleaseMemory(bufferMemory);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var values = new List<string?>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            values.Add(msg.Value);
            if (values.Count >= 3)
            {
                break;
            }
        }

        await Assert.That(values).Count().IsEqualTo(3);
        await Assert.That(values[0]).IsEqualTo("warmup");
        await Assert.That(values[1]).IsEqualTo("first");
        await Assert.That(values[2]).IsEqualTo("second");
    }

    [Test]
    public async Task SustainedProduction_ContinuousWaves_OrderingPreserved()
    {
        // Stress test: sustained continuous production with multiple waves and no explicit
        // flushes between waves. Each wave fires concurrent produces while previous waves'
        // deferred chains may still be completing. This exercises the interaction between
        // active deferred chains and new drain cycles.

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        const int waves = 10;
        const int messagesPerWave = 100;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-sustained")
            .WithAcks(Acks.All)
            .WithBatchSize(512)
            .WithLinger(TimeSpan.FromMilliseconds(2))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 4);

        // Track per-partition sequence counters
        int[] partitionSeq = new int[4];

        for (int wave = 0; wave < waves; wave++)
        {
            for (int i = 0; i < messagesPerWave; i++)
            {
                int p = i % 4;
                int seq = partitionSeq[p]++;
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p{p}-key",
                    Value = $"p{p}-seq-{seq:D4}",
                    Partition = p
                }, CancellationToken.None);
            }

            // Don't flush between waves — let deferred chains overlap with new drains
        }

        // Flush to ensure all messages are delivered
        await producer.FlushWithTimeoutAsync();

        // Consume and verify using Assign (no consumer group = no rebalance duplicates)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 4).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        for (int p = 0; p < 4; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = waves * messagesPerWave + 4; // +4 for warmup (one per partition)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        for (int p = 0; p < 4; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            int expectedCount = partitionSeq[p];
            await Assert.That(partitionMessages).Count().IsEqualTo(expectedCount);

            for (int i = 0; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }

            for (int i = 1; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Offset)
                    .IsGreaterThan(partitionMessages[i - 1].Offset);
            }
        }
    }

    [Test]
    public async Task BatchPoolRecycling_NoCrossPartitionContamination()
    {
        // Regression test for batch pool recycling bug: when the linger timer (different thread)
        // completes a batch and returns it to the pool, a stale thread-local cache entry can cause
        // subsequent messages to be appended to the wrong partition's batch.
        //
        // This test maximizes the probability of triggering the bug by using:
        // - Many partitions (8) to increase pool recycling across partitions
        // - Tiny batch size (256 bytes) so batches fill and rotate frequently
        // - Short linger (1ms) so the linger timer aggressively completes undersized batches
        // - Round-robin partition cycling to keep all cache entries populated
        // - No flushes between waves to let linger timer and produce thread race

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 8);
        const int waves = 20;
        const int messagesPerWave = 80; // 10 per partition per wave

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-pool-recycling")
            .WithAcks(Acks.All)
            .WithBatchSize(256) // Tiny: forces very frequent batch rotation
            .WithLinger(TimeSpan.FromMilliseconds(1)) // Aggressive linger timer
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 8);

        int[] partitionSeq = new int[8];

        for (int wave = 0; wave < waves; wave++)
        {
            for (int i = 0; i < messagesPerWave; i++)
            {
                int p = i % 8;
                int seq = partitionSeq[p]++;
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p{p}-key",
                    Value = $"p{p}-seq-{seq:D4}",
                    Partition = p
                }, CancellationToken.None);
            }

            // Small delay between waves to give the linger timer a chance to fire
            // and complete batches on a different thread — this is the race window
            if (wave % 5 == 4)
            {
                await Task.Delay(5);
            }
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 8).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        for (int p = 0; p < 8; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = waves * messagesPerWave + 8; // +8 for warmup (one per partition)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        for (int p = 0; p < 8; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            int expectedCount = partitionSeq[p];

            // Verify correct count per partition
            await Assert.That(partitionMessages).Count().IsEqualTo(expectedCount);

            // Verify NO cross-partition contamination: every message must have the correct prefix
            for (int i = 0; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }
        }
    }

    [Test]
    public async Task LingerDrivenCompletion_RapidPartitionCycling_NoCrossContamination()
    {
        // Regression test: targets the specific scenario where the linger timer completes
        // batches before they fill up. With a very large batch size (64KB) and short linger (1ms),
        // batches are ALWAYS completed by the linger timer (never by being full). This maximizes
        // the window where recycled batch objects can be rented for different partitions while
        // stale thread-local cache entries still reference them.

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        const int messagesPerPartition = 300;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-linger-recycling")
            .WithAcks(Acks.All)
            .WithBatchSize(65536) // Large: batches never fill up from size alone
            .WithLinger(TimeSpan.FromMilliseconds(1)) // Very short: linger timer always fires first
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 4);

        // Produce in bursts with small gaps to let the linger timer fire between bursts
        for (int burst = 0; burst < 10; burst++)
        {
            for (int i = 0; i < messagesPerPartition / 10; i++)
            {
                for (int p = 0; p < 4; p++)
                {
                    int seq = burst * (messagesPerPartition / 10) + i;
                    await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"p{p}-key",
                        Value = $"p{p}-seq-{seq:D4}",
                        Partition = p
                    }, CancellationToken.None);
                }
            }

            // Gap between bursts: gives linger timer time to complete and pool batches
            await Task.Delay(3);
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 4).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        for (int p = 0; p < 4; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = 4 * messagesPerPartition + 4; // +4 for warmup (one per partition)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        for (int p = 0; p < 4; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(messagesPerPartition);

            for (int i = 0; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }
        }
    }

    [Test]
    public async Task ManyPartitions_FrequentBatchRotation_NoMisrouting()
    {
        // Regression test: 16 partitions with tiny batches forces maximum pool churn.
        // With 16 partitions and a 256-byte batch size, each batch holds ~7 messages.
        // Round-robin across 16 partitions means each partition gets 1 message every 16 calls,
        // so batches take ~112 Send() calls to fill — but the linger timer fires first.
        // This creates a scenario where the pool constantly recycles batches across partitions.

        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 16);
        const int messagesPerPartition = 100;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-many-partitions-rotation")
            .WithAcks(Acks.All)
            .WithBatchSize(256)
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.WarmUpAllPartitionsAsync(topic, 16);

        for (int i = 0; i < messagesPerPartition; i++)
        {
            for (int p = 0; p < 16; p++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"p{p}-key",
                    Value = $"p{p}-seq-{i:D4}",
                    Partition = p
                }, CancellationToken.None);
            }

            // Periodic small delay to trigger linger timer between batches
            if (i % 20 == 19)
            {
                await Task.Delay(3);
            }
        }

        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(Enumerable.Range(0, 16).Select(p => new TopicPartition(topic, p)).ToArray());

        var messagesByPartition = new Dictionary<int, List<ConsumeResult<string, string>>>();
        for (int p = 0; p < 16; p++)
        {
            messagesByPartition[p] = [];
        }

        int totalExpected = 16 * messagesPerPartition + 16; // +16 for warmup (one per partition)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messagesByPartition[msg.Partition].Add(msg);
            int total = messagesByPartition.Values.Sum(l => l.Count);
            if (total >= totalExpected)
            {
                break;
            }
        }

        for (int p = 0; p < 16; p++)
        {
            var partitionMessages = messagesByPartition[p]
                .Where(m => m.Key != "warmup").ToList();
            await Assert.That(partitionMessages).Count().IsEqualTo(messagesPerPartition);

            for (int i = 0; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Value).IsEqualTo($"p{p}-seq-{i:D4}");
            }

            for (int i = 1; i < partitionMessages.Count; i++)
            {
                await Assert.That(partitionMessages[i].Offset)
                    .IsGreaterThan(partitionMessages[i - 1].Offset);
            }
        }
    }
}
