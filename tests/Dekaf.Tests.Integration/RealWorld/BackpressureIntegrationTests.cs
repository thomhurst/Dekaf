using System.Collections.Concurrent;
using System.Diagnostics;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Integration tests for backpressure behavior with real Kafka.
/// Verifies buffer memory limits, MaxBlock timeout, message delivery under pressure,
/// and concurrent producer behavior with shared buffer memory.
/// </summary>
[Category("Backpressure")]
public sealed class BackpressureIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task AwaitedProduce_BufferMemoryBackpressure_CompletesThroughBrokerAck()
    {
        const int BufferMemory = 65_536;
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using var producer = (KafkaProducer<string, string>)await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-awaited-backpressure-handoff")
            .WithBufferMemory(BufferMemory)
            .WithMaxBlock(TimeSpan.FromSeconds(30))
            .WithLinger(TimeSpan.Zero)
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warm metadata so the next ProduceAsync enters the synchronous fast path.
        await producer.ProduceAsync(topic, "warmup-key", "warmup-value");

        RecordAccumulator accumulator = producer.RecordAccumulator;
        await Assert.That(accumulator.TryReserveMemoryForTest(BufferMemory)).IsTrue();
        bool reservationHeld = true;

        try
        {
            long pendingBefore = accumulator.PendingAppendDrainEntryCountForTest;
            ValueTask<RecordMetadata> produce = producer.ProduceAsync(topic, "backpressured-key", "backpressured-value");

            bool enteredDrain = SpinWait.SpinUntil(
                () => accumulator.PendingAppendDrainEntryCountForTest > pendingBefore,
                TimeSpan.FromSeconds(5));
            await Assert.That(enteredDrain).IsTrue();
            // The drain owner temporarily moves every candidate out of the pending-append
            // queue while it evaluates admission, so a bare count read here races the scan
            // and can observe 0 (CI flake). Wait for the parked op to be visible between
            // scan windows; admission cannot succeed while the reservation holds all memory.
            await WaitForConditionAsync(
                () => accumulator.PendingAppendCountForTest == 1,
                TimeSpan.FromSeconds(5),
                description: "backpressured append never parked in the pending-append queue");
            await Assert.That(produce.IsCompleted).IsFalse();

            accumulator.ReleaseMemory(BufferMemory);
            reservationHeld = false;

            RecordMetadata metadata = await produce.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(metadata.Topic).IsEqualTo(topic);
            await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(1);
            await Assert.That(accumulator.PendingAppendDrainEntryCountForTest)
                .IsGreaterThan(pendingBefore);
            await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(0);
        }
        finally
        {
            if (reservationHeld)
            {
                accumulator.ReleaseMemory(BufferMemory);
            }
        }
    }

    [Test]
    public async Task BufferFull_ProduceBlocks_UntilBatchSent()
    {
        // Arrange - very small buffer to trigger backpressure quickly
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-buffer-blocks")
            .WithBufferMemory(65536) // 64KB buffer
            .WithMaxBlock(TimeSpan.FromMinutes(2))
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - produce more data than the buffer can hold
        string messageValue = new string('x', 1000); // ~1KB per message
        const int MessageCount = 200; // ~200KB > 64KB buffer

        var produceTasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            produceTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = messageValue
            }, CancellationToken.None));
        }

        // All should eventually complete (backpressure unblocks as batches are sent)
        var results = new List<RecordMetadata>();
        foreach (ValueTask<RecordMetadata> task in produceTasks)
        {
            results.Add(await task.ConfigureAwait(false));
        }

        // Assert - all messages delivered
        await Assert.That(results.Count).IsEqualTo(MessageCount);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task MaxBufferedRecordsFull_ProduceAndFireWait_UntilBatchesAreDelivered()
    {
        // The record-count limit binds long before BufferMemory: every produce past the tenth
        // buffered record waits for a delivered batch to free its records.
        const int MaxBufferedRecords = 10;
        const int MessageCount = 200;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using var producer = (KafkaProducer<string, string>)await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-max-buffered-records")
            .WithMaxBufferedRecords(MaxBufferedRecords)
            .WithMaxBlock(TimeSpan.FromMinutes(2))
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var produceTasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            var message = new ProducerMessage<string, string> { Topic = topic, Key = $"key-{i}", Value = $"value-{i}" };
            if (i % 2 == 0)
            {
                produceTasks.Add(producer.ProduceAsync(message, CancellationToken.None));
            }
            else
            {
                await producer.FireAsync(message);
            }

            await Assert.That(producer.RecordAccumulator.BufferedRecords).IsLessThanOrEqualTo(MaxBufferedRecords);
        }

        foreach (ValueTask<RecordMetadata> task in produceTasks)
        {
            RecordMetadata metadata = await task;
            await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
        }

        await producer.FlushAsync();
        await WaitForConditionAsync(
            () => producer.RecordAccumulator.BufferedRecords == 0,
            TimeSpan.FromSeconds(10),
            description: "delivered batches did not release their buffered records");
    }

    [Test]
    public async Task BackpressureDoesNotCauseMessageLoss()
    {
        // Arrange - constrained buffer to exercise backpressure, but large enough to drain
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-no-loss")
            .WithBufferMemory(1_048_576) // 1MB
            .WithLinger(TimeSpan.FromMilliseconds(10))
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        string messageValue = new string('x', 500);
        const int MessageCount = 500;

        // Act - rapid-fire production
        var produceTasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            produceTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = messageValue
            }, CancellationToken.None));
        }

        var results = new List<RecordMetadata>();
        foreach (ValueTask<RecordMetadata> task in produceTasks)
        {
            results.Add(await task.ConfigureAwait(false));
        }

        await Assert.That(results.Count).IsEqualTo(MessageCount);

        // Verify by consuming all messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-no-loss")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var consumed = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            consumed.Add(msg);
            if (consumed.Count >= MessageCount)
            {
                break;
            }
        }

        // Assert - no message loss
        await Assert.That(consumed.Count).IsEqualTo(MessageCount);
    }

    [Test]
    public async Task ConcurrentProducers_SharedInstance_AllMessagesDelivered()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-concurrent")
            .WithBufferMemory(262144) // 256KB
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        const int TasksCount = 5;
        const int MessagesPerTask = 100;
        var allResults = new ConcurrentBag<RecordMetadata>();

        // Act - 5 concurrent tasks each producing 100 messages
        var tasks = new List<Task>();
        for (int t = 0; t < TasksCount; t++)
        {
            int taskId = t;
            tasks.Add(Task.Run(async () =>
            {
                for (int i = 0; i < MessagesPerTask; i++)
                {
                    RecordMetadata result = await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"task-{taskId}-key-{i}",
                        Value = $"task-{taskId}-value-{i}"
                    }, CancellationToken.None).ConfigureAwait(false);
                    allResults.Add(result);
                }
            }));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Assert - all messages delivered
        await Assert.That(allResults.Count).IsEqualTo(TasksCount * MessagesPerTask);
        foreach (RecordMetadata result in allResults)
        {
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    [Test]
    public async Task FireAndForget_WithSmallBuffer_AllDelivered()
    {
        // Arrange - Send() with constrained buffer tests backpressure in fire-and-forget mode
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-ff-backpressure")
            .WithBufferMemory(1_048_576) // 1MB
            .WithLinger(TimeSpan.FromMilliseconds(10))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        string messageValue = new string('x', 500);
        const int MessageCount = 300;

        // Act - fire-and-forget with small buffer
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = messageValue
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Verify delivery
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-ff-backpressure")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var consumed = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            consumed.Add(msg);
            if (consumed.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(consumed.Count).IsEqualTo(MessageCount);
    }

    [Test]
    public async Task SmallBuffer_HighThroughput_NoDeadlock()
    {
        // This test verifies that even with backpressure, the system doesn't deadlock
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-no-deadlock")
            .WithBufferMemory(1_048_576) // 1MB
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        string messageValue = new string('x', 200);
        const int MessageCount = 1000;

        // Act - produce with strict timeout to detect deadlocks
        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        var produceTasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            produceTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = messageValue
            }, CancellationToken.None));
        }

        var results = new List<RecordMetadata>();
        foreach (ValueTask<RecordMetadata> task in produceTasks)
        {
            results.Add(await task.ConfigureAwait(false));
        }

        sw.Stop();

        // Assert - completed without deadlock
        await Assert.That(results.Count).IsEqualTo(MessageCount);
        await Assert.That(sw.Elapsed.TotalSeconds).IsLessThan(120);
    }

    /// <summary>
    /// Batch arenas created while live arenas exceed the live-arena allowance are charged against
    /// BufferMemory. Through the public producer, the charge back-pressures appends until the
    /// sender delivers batches and frees their arenas; every record is delivered and the charge
    /// returns to zero.
    /// </summary>
    [Test]
    public async Task LiveArenaBound_ChargesArenasToBufferMemory_AndDeliversEveryRecord()
    {
        const int PartitionCount = 6;
        const int MessageCount = 600;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);

        await using var producer = (KafkaProducer<string, string>)await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-live-arena-bound")
            .WithBufferMemory(128UL * 1024)
            .WithBatchSize(16 * 1024)
            .WithMaxBlock(TimeSpan.FromSeconds(60))
            .WithLinger(TimeSpan.FromMilliseconds(100))
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Every arena is over an allowance of zero, so each new batch charges BufferMemory with
        // its arena (BatchSize + 12.5%): a few open batches fill the 128 KiB buffer.
        RecordAccumulator accumulator = producer.RecordAccumulator;
        var budget = new LiveArenaBudget(0);
        accumulator.UseLiveArenaBudgetForTest(budget);

        // Warm metadata so the appends below take the synchronous fast path.
        await producer.ProduceAsync(topic, "warmup-key", "warmup-value");

        string payload = new string('x', 200);
        var produceTasks = new List<Task<RecordMetadata>>(MessageCount);
        long peakChargedBytes = 0;
        for (int i = 0; i < MessageCount; i++)
        {
            produceTasks.Add(producer.ProduceAsync(topic, $"key-{i}", payload).AsTask());
            // Sample while appending: under load the 100 ms linger can pass, and batches can be
            // delivered and their charge released, before a single read after the loop.
            peakChargedBytes = Math.Max(peakChargedBytes, accumulator.ArenaChargedBytes);
        }

        await Assert.That(peakChargedBytes).IsGreaterThan(0);

        RecordMetadata[] results = await Task.WhenAll(produceTasks).WaitAsync(TimeSpan.FromSeconds(90));
        await Assert.That(results).Count().IsEqualTo(MessageCount);
        await Assert.That(results.All(static metadata => metadata.Offset >= 0)).IsTrue();

        await producer.FlushAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForConditionAsync(
            () => accumulator.ArenaChargedBytes == 0 && budget.LiveBytes == 0 && accumulator.BufferedBytes == 0,
            TimeSpan.FromSeconds(10),
            description: "arena charges were not released after every batch was delivered");
    }
}
