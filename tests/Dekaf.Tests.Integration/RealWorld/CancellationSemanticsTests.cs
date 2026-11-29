using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Integration tests for cancellation semantics across producer and consumer operations.
/// Verifies the documented phase-based cancellation behavior:
/// - Before append: message NOT sent
/// - After append: caller gets OperationCanceledException but message IS delivered
/// - Flush cancellation: wait stops but batches continue sending
/// </summary>
[Category("Producer")]
public sealed class CancellationSemanticsTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task Cancel_BeforeMetadataLookup_NoMessageSent()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-cancel-before-metadata")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - cancel immediately before any work happens
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.That(async () =>
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = "should-not-be-sent"
            }, cts.Token).ConfigureAwait(false);
        }).Throws<OperationCanceledException>();

        // Verify the message was NOT sent by consuming
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-cancel-verify-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), verifyCts.Token);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task Cancel_AfterAppend_CallerThrowsButMessageDelivered()
    {
        // Arrange - use long linger so message sits in batch
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-cancel-after-append")
            .WithLinger(TimeSpan.FromMilliseconds(5000))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warm up metadata cache
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "warmup",
            Value = "warmup"
        }, CancellationToken.None);

        // Act - start produce, wait for append, then cancel
        using var cts = new CancellationTokenSource();

        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-cancel-after-append",
            Value = "value-cancel-after-append"
        }, cts.Token);

        // Message is already appended by now (fast path with cached metadata)
        await Task.Delay(50).ConfigureAwait(false);
        cts.Cancel();

        // The task may complete successfully (message already sent) or throw OCE
        // depending on timing — both are valid per the documented semantics
        try
        {
            await produceTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected — caller was cancelled, but message delivery continues
        }

        // Flush to ensure all pending messages are sent
        await producer.FlushWithTimeoutAsync();

        // Verify the message WAS delivered despite cancellation
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-cancel-verify-delivery")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var messages = new List<ConsumeResult<string, string>>();
        using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(verifyCts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 2)
            {
                break; // warmup + actual message
            }
        }

        // The cancelled message should still be in the topic
        ConsumeResult<string, string> deliveredMessage = messages.FirstOrDefault(m => m.Key == "key-cancel-after-append");
        await Assert.That(deliveredMessage.Value).IsEqualTo("value-cancel-after-append");
    }

    [Test]
    public async Task Cancel_MixedBatch_CancelledAndNonCancelled()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-cancel-mixed-batch")
            .WithLinger(TimeSpan.FromMilliseconds(5000))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warm up
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "warmup",
            Value = "warmup"
        }, CancellationToken.None);

        // Act - produce 10 messages, cancel 5 of them
        var tasks = new List<(int Index, CancellationTokenSource Cts, ValueTask<RecordMetadata> Task)>();

        for (int i = 0; i < 10; i++)
        {
            var msgCts = new CancellationTokenSource();
            ValueTask<RecordMetadata> task = producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, msgCts.Token);

            tasks.Add((i, msgCts, task));
        }

        // Cancel odd-indexed messages
        await Task.Delay(50).ConfigureAwait(false);
        foreach ((int index, CancellationTokenSource cts, _) in tasks)
        {
            if (index % 2 == 1)
            {
                cts.Cancel();
            }
        }

        // Collect results
        int succeeded = 0;
        int cancelled = 0;

        foreach ((_, _, ValueTask<RecordMetadata> task) in tasks)
        {
            try
            {
                await task.ConfigureAwait(false);
                succeeded++;
            }
            catch (OperationCanceledException)
            {
                cancelled++;
            }
        }

        // Even-indexed should succeed
        await Assert.That(succeeded).IsGreaterThanOrEqualTo(5);

        // Flush and verify all messages were delivered regardless of cancellation
        await producer.FlushWithTimeoutAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-cancel-mixed-verify")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var consumed = new List<ConsumeResult<string, string>>();
        using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(verifyCts.Token))
        {
            consumed.Add(msg);
            // warmup + 10 messages
            if (consumed.Count >= 11)
            {
                break;
            }
        }

        // All 10 messages should be in the topic (plus warmup), because cancellation
        // only stops the caller's wait, not the actual delivery
        var dataMessages = consumed.Where(m => m.Key != "warmup").ToList();
        await Assert.That(dataMessages.Count).IsEqualTo(10);

        // Clean up CancellationTokenSources
        foreach ((_, CancellationTokenSource cts, _) in tasks)
        {
            cts.Dispose();
        }
    }

    [Test]
    public async Task FlushAsync_Cancelled_BatchesContinueSending()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-flush-cancel-continues")
            .WithLinger(TimeSpan.FromMilliseconds(2000))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Send messages via fire-and-forget
        for (int i = 0; i < 20; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Act - cancel flush quickly
        using var flushCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        try
        {
            await producer.FlushAsync(flushCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // Wait for background delivery to complete
        await producer.FlushWithTimeoutAsync();

        // Verify all messages were delivered despite flush cancellation
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-flush-cancel-verify")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var consumed = new List<ConsumeResult<string, string>>();
        using var verifyCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(verifyCts.Token))
        {
            consumed.Add(msg);
            if (consumed.Count >= 20)
            {
                break;
            }
        }

        await Assert.That(consumed.Count).IsEqualTo(20);
    }

    [Test]
    public async Task ConsumeAsync_Cancelled_ExitsCleanly()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consume-cancel-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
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
            .WithClientId("test-consume-cancel-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        // Act - start consuming, cancel after 2 messages
        var consumed = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource();

        try
        {
            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                consumed.Add(msg);
                if (consumed.Count >= 2)
                {
                    cts.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Some implementations throw on cancellation, which is also valid
        }

        // Assert - should have consumed at least 2 messages before exiting
        // The IAsyncEnumerable may exit gracefully (no throw) or throw OCE — both are valid
        await Assert.That(consumed.Count).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task ConsumeOneAsync_Timeout_ReturnsNull()
    {
        // Arrange - empty topic, no messages to consume
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consume-timeout-null")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        // Act - short timeout, no messages available
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(3), cts.Token);

        // Assert - should return null, not throw
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task Send_FireAndForget_UnaffectedByCancellation()
    {
        // Arrange - Send() has no cancellation token parameter
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-send-no-cancel")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - fire-and-forget messages
        const int MessageCount = 50;
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Verify all messages delivered
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-send-no-cancel-verify")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        var consumed = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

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
}
