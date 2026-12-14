using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Tests for graceful shutdown and restart patterns.
/// Verifies that consumers can stop cleanly and resume from the correct position,
/// which is critical for at-least-once and exactly-once processing guarantees.
/// </summary>
[Category("Consumer")]
public sealed class GracefulShutdownTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task GracefulShutdown_CloseAndRestart_ResumesFromCommittedOffset()
    {
        // Simulate: service processes some messages, shuts down, new instance resumes
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"restart-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 10 messages
        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // First instance: process 5 messages, commit, shut down
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            int count = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                count++;
                if (count >= 5)
                {
                    await consumer1.CommitAsync();
                    break;
                }
            }

            // Graceful close leaves the group immediately
            await consumer1.CloseAsync();
        }

        // Second instance: should resume from offset 5
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? firstMsg = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token);

        await Assert.That(firstMsg).IsNotNull();
        await Assert.That(firstMsg!.Value.Offset).IsEqualTo(5);
        await Assert.That(firstMsg.Value.Value).IsEqualTo("value-5");
    }

    [Test]
    [Arguments(1)]
    [Arguments(100_000)]
    public async Task CloseAsync_ManualAssignment_LaterReadsAndCommitsThrow(int queuedMinMessages)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"closed-consumer-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cts.Token);
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(topic, "key", $"value-{i}", cts.Token);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(queuedMinMessages)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cts.Token);
        consumer.Partitions.Assign(new TopicPartition(topic, 0));

        // One stream is already being read when the consumer closes.
        await using IAsyncEnumerator<ConsumeResult<string, string>> stream =
            consumer.ConsumeAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        await Assert.That(await stream.MoveNextAsync()).IsTrue();
        await Assert.That(stream.Current.Offset).IsEqualTo(0);

        await consumer.CloseAsync(cts.Token);

        await Assert.That(async () => await stream.MoveNextAsync()).Throws<ObjectDisposedException>();
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(2), cts.Token))
            .Throws<ObjectDisposedException>();
        await Assert.That(async () => await consumer.ConsumeAsync(cts.Token).FirstAsync(cts.Token))
            .Throws<ObjectDisposedException>();
        await Assert.That(async () => await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 3)], cts.Token))
            .Throws<ObjectDisposedException>();

        await using IKafkaConsumer<string, string> reader = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cts.Token);
        await Assert.That(await reader.Positions.GetCommittedOffsetAsync(new TopicPartition(topic, 0), cts.Token)).IsNull();
    }

    [Test]
    public async Task GracefulShutdown_CloseAsync_FiresPartitionStopCallbackBeforeLeavingGroup()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string groupId = $"stop-callback-{Guid.NewGuid():N}";
        var listener = new StopTrackingRebalanceListener();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithRebalanceListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? message = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(message).IsNotNull();

        TopicPartition[] assignmentBeforeClose = consumer.Assignment.ToArray();

        await consumer.CloseAsync(cts.Token);

        await Assert.That(listener.StoppedPartitions).Count().IsEqualTo(1);
        await Assert.That(listener.StoppedPartitions[0]).IsEquivalentTo(assignmentBeforeClose, EqualityComparer<TopicPartition>.Default);
        await Assert.That(consumer.Assignment).IsEmpty();
    }

    [Test]
    public async Task GracefulShutdown_PartitionStopTimeout_CancelsCallbackAndCloses()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"stop-timeout-{Guid.NewGuid():N}";
        var listener = new BlockingStopRebalanceListener();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithRebalanceListener(listener)
            .WithPartitionStopTimeout(TimeSpan.FromMilliseconds(50))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        try
        {
            consumer.Subscribe(topic);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConsumeResult<string, string>? message = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
            await Assert.That(message).IsNotNull();

            Task close = consumer.CloseAsync().AsTask();

            await listener.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await close.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(listener.Completed.Task.IsCompleted).IsFalse();
            await Assert.That(consumer.Assignment).IsEmpty();
        }
        finally
        {
            listener.Release.TrySetResult();
            await listener.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await consumer.DisposeAsync();
        }
    }

    [Test]
    public async Task GracefulShutdown_AtLeastOnceProcessing_NoMessageLoss()
    {
        // Simulate at-least-once: commit only after successful processing
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"at-least-once-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        var processedMessages = new List<string>();

        // First consumer: process 3 messages, commit after each
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                processedMessages.Add(msg.Value);
                await consumer1.CommitAsync();

                if (processedMessages.Count >= 3)
                {
                    break;
                }
            }

            // Graceful close so the second consumer can join immediately
            await consumer1.CloseAsync();
        }

        // Second consumer: should get messages starting from offset 3
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer2.ConsumeAsync(cts2.Token))
        {
            processedMessages.Add(msg.Value);
            await consumer2.CommitAsync();
            if (processedMessages.Count >= 10)
            {
                break;
            }
        }

        // All 10 messages should have been processed across both instances
        await Assert.That(processedMessages).Count().IsEqualTo(10);
        for (int i = 0; i < 10; i++)
        {
            await Assert.That(processedMessages[i]).IsEqualTo($"value-{i}");
        }
    }

    [Test]
    public async Task GracefulShutdown_UncommittedMessages_RedeliveredOnRestart()
    {
        // If consumer closes without committing, messages are redelivered
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"uncommitted-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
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

        // First consumer: read 3 messages but DON'T commit (simulating incomplete processing)
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            int count = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                count++;
                // Intentionally NOT committing to simulate incomplete processing
                if (count >= 3)
                {
                    break;
                }
            }

            // Still close gracefully so the group is freed for the next consumer
            await consumer1.CloseAsync();
        }

        // Second consumer: should get ALL messages since nothing was committed
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer2.ConsumeAsync(cts2.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 5)
            {
                break;
            }
        }

        // All messages redelivered from offset 0
        await Assert.That(messages).Count().IsEqualTo(5);
        await Assert.That(messages[0].Offset).IsEqualTo(0);
        await Assert.That(messages[0].Value).IsEqualTo("value-0");
    }

    [Test]
    public async Task GracefulShutdown_DisposeCommitsAutoOffsets()
    {
        // Auto-commit mode should commit on graceful dispose
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"auto-dispose-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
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

        // First consumer with auto-commit: consume all 5, then dispose
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Auto)
            .WithAutoCommitInterval(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            int count = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                count++;
                if (count >= 5)
                {
                    break;
                }
            }

            // CloseAsync should trigger final auto-commit
            await consumer1.CloseAsync();
        }

        // Second consumer should not re-read already committed messages
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        // At-least-once: the 5th record (offset 4) was consumed but the loop broke while
        // holding it, so it is unproven and redelivered. Everything before it is committed.
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ConsumeResult<string, string>? result = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(5), cts2.Token);

        // Either null (no messages) or offset >= 4 (proven prefix committed)
        if (result.HasValue)
        {
            await Assert.That(result.Value.Offset).IsGreaterThanOrEqualTo(4);
        }
    }

    [Test]
    public async Task GracefulShutdown_ManualCommitPerMessage_PreciseResumePoint()
    {
        // Commit after each message for precise resume control
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"per-msg-commit-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Process exactly 7 messages with per-message commits
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            int count = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                count++;
                // Commit specific offset (next offset to consume)
                await consumer1.CommitAsync(
                [
                    new TopicPartitionOffset(msg.Topic, msg.Partition, msg.Offset + 1)
                ]);

                if (count >= 7)
                {
                    break;
                }
            }

            // Graceful close frees the group
            await consumer1.CloseAsync();
        }

        // Resume should start exactly at offset 7
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? firstMsg = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token);

        await Assert.That(firstMsg).IsNotNull();
        await Assert.That(firstMsg!.Value.Offset).IsEqualTo(7);
        await Assert.That(firstMsg.Value.Value).IsEqualTo("value-7");
    }

    [Test]
    public async Task GracefulShutdown_SeekAndReprocess_FullReplayFromBeginning()
    {
        // Simulate reprocessing: consumer seeks back to beginning to replay all events
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"reprocess-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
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
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // First pass: consume all 5
        var firstPass = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            firstPass.Add(msg.Value);
            if (firstPass.Count >= 5)
            {
                break;
            }
        }

        await Assert.That(firstPass).Count().IsEqualTo(5);

        // Seek back to beginning for reprocessing
        consumer.SeekToBeginning(new TopicPartition(topic, 0));

        // Second pass: replay all messages
        var secondPass = new List<string>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts2.Token))
        {
            secondPass.Add(msg.Value);
            if (secondPass.Count >= 5)
            {
                break;
            }
        }

        await Assert.That(secondPass).Count().IsEqualTo(5);
        await Assert.That(secondPass).IsEquivalentTo(firstPass, StringComparer.Ordinal);
    }

    private sealed class StopTrackingRebalanceListener : IRebalanceListener, IPartitionStopListener
    {
        public List<List<TopicPartition>> StoppedPartitions
        {
            get;
        } = [];

        public ValueTask OnPartitionsAssignedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsStoppedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            StoppedPartitions.Add(partitions.ToList());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingStopRebalanceListener : IRebalanceListener, IPartitionStopListener
    {
        public TaskCompletionSource CancellationObserved
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Completed
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnPartitionsAssignedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnPartitionsStoppedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            using CancellationTokenRegistration registration = cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(),
                CancellationObserved);
            try
            {
                await Release.Task.ConfigureAwait(false);
            }
            finally
            {
                Completed.TrySetResult();
            }
        }
    }
}
