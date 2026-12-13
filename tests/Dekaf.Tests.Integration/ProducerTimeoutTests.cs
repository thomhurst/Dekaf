using System.Net;
using System.Net.Sockets;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for producer timeout behavior and delivery guarantees,
/// focusing on linger timing, MaxBlock semantics, cancellation before append,
/// and flush completion semantics.
/// </summary>
[Category("Producer")]
public sealed class ProducerTimeoutTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Linger_BatchSentAfterLingerExpires_EvenIfNotFull()
    {
        // Arrange - Configure a short linger so the batch sends after the timer expires,
        // even though we only send one small message (batch is far from full).
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-linger-expiry")
            .WithLinger(TimeSpan.FromMilliseconds(100))
            .WithBatchSize(1_048_576) // 1MB batch - one small message will never fill this
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - Send a single small message via fire-and-forget, then wait for linger to expire
        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "linger-key",
            Value = "linger-value"
        }, CancellationToken.None);

        // The message should be delivered after the linger timer expires (~100ms),
        // not after the batch fills up.
        RecordMetadata metadata = await produceTask;

        // Assert - Message was delivered successfully despite not filling the batch
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);

        // Verify the message is actually readable from Kafka
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, metadata.Partition));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("linger-key");
        await Assert.That(result!.Value.Value).IsEqualTo("linger-value");
    }

    [Test]
    public async Task FireAndForget_MultiplePartitions_DeliversAfterLingerWithoutFlush()
    {
        const int PartitionCount = 2;
        const int RecordsPerPartition = 256;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-deferred-linger-multiple-partitions")
            .WithLinger(TimeSpan.FromMilliseconds(50))
            .WithBatchSize(8_192)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int remaining = PartitionCount * RecordsPerPartition;
        string value = new string('x', 128);
        for (int i = 0; i < RecordsPerPartition; i++)
        {
            for (int partition = 0; partition < PartitionCount; partition++)
            {
                await producer.FireAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = partition,
                    Key = $"key-{i}",
                    Value = value
                }, (_, error) =>
                {
                    if (error is not null)
                    {
                        delivered.TrySetException(error);
                    }
                    else if (Interlocked.Decrement(ref remaining) == 0)
                    {
                        delivered.TrySetResult();
                    }
                });
            }
        }

        // No FlushAsync: partially filled tails must be delivered by the linger loop.
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(Volatile.Read(ref remaining)).IsEqualTo(0);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();
        consumer.Assign(Enumerable.Range(0, PartitionCount).Select(p => new TopicPartition(topic, p)).ToArray());
        List<ConsumeResult<string, string>> messages = await ConsumeMessagesAsync(consumer, PartitionCount * RecordsPerPartition);
        for (int partition = 0; partition < PartitionCount; partition++)
        {
            string[] keys = messages.Where(message => message.Partition == partition)
                .Select(message => message.Key!).ToArray();
            await Assert.That(keys.Length).IsEqualTo(RecordsPerPartition);
            for (int i = 0; i < RecordsPerPartition; i++)
            {
                await Assert.That(keys[i]).IsEqualTo($"key-{i}");
            }
        }
    }

    [Test]
    public async Task BootstrapResolveTimeout_ExceededWaitingForMetadata_ErrorPropagated()
    {
        // Arrange & Act - Resolve the invalid bootstrap server deterministically so metadata lookup will fail.
        // KIP-909 gives bootstrap DNS resolution an independent deadline, then surfaces
        // the dedicated resolution exception rather than hanging.
        var sw = System.Diagnostics.Stopwatch.StartNew();

        BootstrapResolutionException? exception = await Assert.ThrowsAsync<BootstrapResolutionException>(async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers("invalid-host-that-does-not-exist:9092")
                .WithDnsResolver(new ClientDnsEndpointResolver(new FailingDnsLookup()))
                .WithClientId("test-bootstrap-resolve-timeout")
                .WithBootstrapResolveTimeout(TimeSpan.FromSeconds(2))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
        });

        sw.Stop();

        // The injected resolver avoids depending on the host DNS timeout.
        await Assert.That(exception!.Timeout).IsEqualTo(TimeSpan.FromSeconds(2));
        await Assert.That(exception.UnresolvedBootstrapServers)
            .IsEquivalentTo(["invalid-host-that-does-not-exist:9092"], StringComparer.Ordinal);
        await Assert.That(exception.InnerException).IsNotNull();
        await Assert.That(sw.Elapsed.TotalSeconds).IsGreaterThanOrEqualTo(2);
        await Assert.That(sw.Elapsed.TotalSeconds).IsLessThan(30);
    }

    [Test]
    public async Task ProduceAsync_WithCancellation_BeforeAppend_PreventsDelivery()
    {
        // Arrange - Cancel the token before calling ProduceAsync.
        // Per CLAUDE.md: "Cancellation before append - message NOT sent"
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-cancel-before-append")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Cancel before producing

        // Act - Should throw immediately without appending the message
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "cancelled-key",
                Value = "cancelled-value"
            }, cts.Token);
        });

        // Assert - The message should NOT have been delivered.
        // Produce a sentinel message to verify the cancelled message is absent.
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "sentinel-key",
            Value = "sentinel-value"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        using var consumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var messages = new List<ConsumeResult<string, string>>();

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(consumeCts.Token))
        {
            messages.Add(msg);
            // We expect only the sentinel message at offset 0
            if (messages.Count >= 1)
            {
                break;
            }
        }

        // The first (and only) message should be the sentinel, not the cancelled one
        await Assert.That(messages).Count().IsEqualTo(1);
        await Assert.That(messages[0].Key).IsEqualTo("sentinel-key");
        await Assert.That(messages[0].Value).IsEqualTo("sentinel-value");
    }

    [Test]
    public async Task FlushAsync_WaitsForPendingMessages_ThenCompletes()
    {
        // Arrange - Send multiple fire-and-forget messages with a long linger,
        // then flush and verify all messages are delivered.
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-flush-waits")
            .WithLinger(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        const int MessageCount = 25;

        // Send fire-and-forget messages
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"flush-key-{i}",
                Value = $"flush-value-{i}"
            }, CancellationToken.None);
        }

        // Act - Flush should block until all pending messages are delivered
        await producer.FlushWithTimeoutAsync();

        // Assert - All messages should be consumable after flush returns
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= MessageCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(MessageCount);

        // Verify message ordering is preserved
        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(messages[i].Key).IsEqualTo($"flush-key-{i}");
            await Assert.That(messages[i].Value).IsEqualTo($"flush-value-{i}");
        }
    }

    [Test]
    public async Task FlushAsync_UnderContinuousConcurrentProduction_CompletesAtCheckpoint()
    {
        // #3386: FlushAsync waits for the records appended before it started, not for a quiet
        // moment. Another task keeps producing to several partitions for the whole flush.
        const int PartitionCount = 3;
        const int MessagesBeforeFlush = 60;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-flush-checkpoint-concurrent")
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        using var stopProducing = new CancellationTokenSource();
        long concurrentProduced = 0L;
        var concurrentProducer = Task.Run(async () =>
        {
            int i = 0;
            while (!stopProducing.IsCancellationRequested)
            {
                await producer.FireAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = i % PartitionCount,
                    Key = $"concurrent-{i}",
                    Value = "concurrent"
                });
                Interlocked.Increment(ref concurrentProduced);
                i++;
            }
        });

        try
        {
            // Production is under way before the flush starts.
            await TestWait.WaitForConditionAsync(
                () => Interlocked.Read(ref concurrentProduced) > 1_000,
                TimeSpan.FromSeconds(30),
                pollIntervalMs: 10,
                description: "concurrent production to start");

            // Delivery handlers run on the sender before a batch leaves the pipeline, so they
            // show what the flush waited for. ProduceAsync tasks are not used here: with tracing
            // or metrics listeners attached (as in this test host) they complete in a queued
            // continuation that can run after the flush's own continuation.
            int delivered = 0;
            int failed = 0;
            for (int i = 0; i < MessagesBeforeFlush; i++)
            {
                // Awaiting FireAsync returns once the record is appended (or handed off under
                // backpressure), so the record precedes the flush.
                await producer.FireAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = i % PartitionCount,
                    Key = $"before-flush-{i}",
                    Value = "before-flush"
                }, (metadata, error) =>
                {
                    if (error is null && metadata.Offset >= 0)
                    {
                        Interlocked.Increment(ref delivered);
                    }
                    else
                    {
                        Interlocked.Increment(ref failed);
                    }
                });
            }

            await producer.FlushWithTimeoutAsync();

            int deliveredAtFlushReturn = Volatile.Read(ref delivered);
            await Assert.That(concurrentProducer.IsCompleted).IsFalse()
                .Because("production continued for the whole flush");
            await Assert.That(Volatile.Read(ref failed)).IsEqualTo(0);
            await Assert.That(deliveredAtFlushReturn).IsEqualTo(MessagesBeforeFlush)
                .Because("every record produced before the flush started is delivered when it returns");
        }
        finally
        {
            stopProducing.Cancel();
            await concurrentProducer;
        }
    }

    [Test]
    public async Task FlushAsync_WithCancellation_StopsWaiting()
    {
        // Arrange - Send messages with a long linger, then cancel the flush.
        // Per CLAUDE.md: "Cancelling stops the caller from waiting, but batches continue sending in background."
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-flush-cancel-stops-waiting")
            .WithLinger(TimeSpan.FromSeconds(30)) // Very long linger to guarantee batch won't send on its own
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Send messages via fire-and-forget
        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - Cancel the flush after a generous timeout (1 second is plenty for the cancellation
        // to propagate, even in slow CI environments)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            await producer.FlushAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected - flush was cancelled before all messages were delivered
        }

        sw.Stop();

        // Assert - Flush should have been cancelled well before the 30-second linger expires.
        // We use a generous upper bound (10s) to avoid flaky tests in slow CI.
        await Assert.That(sw.Elapsed.TotalSeconds).IsLessThan(10);

        // Whether flush was cancelled or completed, messages should eventually be delivered.
        // Flush again without cancellation to ensure all messages are delivered before consuming.
        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var consumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(consumeCts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 10)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(10);
    }

    private sealed class FailingDnsLookup : IDnsLookup
    {
        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            return ValueTask.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
        }

        public ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            return ValueTask.FromException<IPHostEntry>(new SocketException((int)SocketError.HostNotFound));
        }
    }
}
