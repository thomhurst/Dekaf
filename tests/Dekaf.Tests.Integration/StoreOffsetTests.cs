using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for OffsetCommitMode behavior.
/// </summary>
[Category("Offsets")]
public class OffsetCommitModeTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task OffsetCommitMode_Manual_CommitAsync_CommitsAllConsumedOffsets()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // Act - consume with manual commit mode
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Consume 3 messages
        int count = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token).ConfigureAwait(false))
        {
            count++;
            if (count >= 3)
            {
                break;
            }
        }

        // Commit - should commit all consumed positions
        await consumer.CommitAsync().ConfigureAwait(false);

        // Verify committed offset is 3 (position after consuming 3 messages)
        long? committed = await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0)).ConfigureAwait(false);

        // Assert - committed offset should be 3 (all consumed messages)
        await Assert.That(committed).IsEqualTo(3);
    }

    [Test]
    public async Task OffsetCommitMode_Manual_CommitAsyncWithOffsets_CommitsSpecificOffsets()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // Act - consume with manual commit mode
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Consume 3 messages but commit only offset 2
        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token).ConfigureAwait(false))
        {
            messages.Add(msg);
            if (messages.Count >= 3)
            {
                break;
            }
        }

        // Commit a specific offset (2)
        await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 2)]).ConfigureAwait(false);

        // Verify committed offset
        long? committed = await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0)).ConfigureAwait(false);

        // Assert - committed offset should be 2 (the specific offset we committed)
        await Assert.That(committed).IsEqualTo(2);
    }

    [Test]
    public async Task OffsetCommitMode_Manual_CommittedOffsetsArePersisted_NewConsumerStartsFromCommittedOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // First consumer: consume 3 messages and commit
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-1")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            int count = 0;
            using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts1.Token).ConfigureAwait(false))
            {
                count++;
                if (count >= 3)
                {
                    break;
                }
            }

            // Commit all consumed offsets
            await consumer1.CommitAsync().ConfigureAwait(false);
        }

        // Second consumer: should start from offset 3
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-2")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token).ConfigureAwait(false);

        // Assert - should start from offset 3 (after the committed offset)
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(3);
        await Assert.That(result.Value.Value).IsEqualTo("value-3");
    }

    [Test]
    public async Task OffsetCommitMode_Manual_WithoutCommit_OffsetsNotPersisted()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // First consumer: consume but don't commit
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-1")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            int count = 0;
            using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts1.Token).ConfigureAwait(false))
            {
                count++;
                if (count >= 3)
                {
                    break;
                }
            }

            // Intentionally NOT calling CommitAsync()
        }

        // Second consumer: should start from beginning (no committed offset)
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-2")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token).ConfigureAwait(false);

        // Assert - should start from offset 0 (no committed offset exists)
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task OffsetCommitMode_Manual_MultipleCommits_CommitsLatestConsumedPosition()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IAsyncEnumerator<ConsumeResult<string, string>> enumerator = consumer.ConsumeAsync(cts.Token).GetAsyncEnumerator();

        try
        {
            // Consume 2 messages and commit
            for (int i = 0; i < 2; i++)
            {
                await enumerator.MoveNextAsync().ConfigureAwait(false);
            }

            await consumer.CommitAsync().ConfigureAwait(false);

            long? committedAfterFirst = await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0)).ConfigureAwait(false);
            await Assert.That(committedAfterFirst).IsEqualTo(2);

            // Consume 2 more messages and commit again
            for (int i = 0; i < 2; i++)
            {
                await enumerator.MoveNextAsync().ConfigureAwait(false);
            }

            await consumer.CommitAsync().ConfigureAwait(false);

            long? committedAfterSecond = await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0)).ConfigureAwait(false);
            await Assert.That(committedAfterSecond).IsEqualTo(4);
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OffsetCommitMode_Auto_CommitsAutomatically()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce messages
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
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // First consumer: consume with auto commit
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-1")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoCommitInterval(TimeSpan.FromMilliseconds(100)) // Fast auto-commit for testing
            .WithOffsetCommitMode(OffsetCommitMode.Auto)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            int count = 0;
            using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts1.Token).ConfigureAwait(false))
            {
                count++;
                if (count >= 3)
                {
                    break;
                }
            }

            // Poll for auto-commit to propagate instead of using a fixed delay.
            // On slow CI runners, 500ms may not be enough for the commit round-trip.
            // At-least-once: the 3rd record (offset 2) was consumed but the loop broke
            // while holding it, so it is unproven — auto-commit covers offsets 0-1 and
            // the committed offset lands at 2.
            var tp = new TopicPartition(topic, 0);
            using var commitCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            long? committedOffset = null;
            while (!commitCts.Token.IsCancellationRequested)
            {
                try
                {
                    long? committed = await consumer1.GetCommittedOffsetAsync(tp).ConfigureAwait(false);
                    if (committed >= 2)
                    {
                        committedOffset = committed;
                        break;
                    }
                }
                catch (IOException ex)
                {
                    // Connection may be resetting, retry
                    TestContext.Current?.OutputWriter?.WriteLine($"Auto-commit polling: IOException caught, retrying: {ex.Message}");
                }

                await Task.Delay(100).ConfigureAwait(false);
            }

            // Ensure the polling loop did not exit due to timeout — auto-commit must have propagated.
            await Assert.That(committedOffset).IsNotNull();
            await Assert.That(committedOffset!.Value).IsGreaterThanOrEqualTo(2);
        }

        // Second consumer: should start after the auto-committed offset
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-2")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        // Consume one message to ensure the consumer has joined the group and has an assignment
        // Use a longer safety timeout for the token than the actual consume timeout
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? result = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(10), cts2.Token).ConfigureAwait(false);

        // If we got a message, it should be offset 2 (the unproven in-doubt record,
        // redelivered) or later. If the topic is fully committed, result may be null.
        if (result.HasValue)
        {
            await Assert.That(result.Value.Offset).IsGreaterThanOrEqualTo(2);
        }
        else
        {
            // No more messages means auto-commit worked and we've consumed everything.
            // Retry GetCommittedOffsetAsync to handle transient IOException from connection
            // churn after consumer1 disposal (coordinator may be mid-rebalance).
            long? committedValue = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    long? committed = await consumer2.GetCommittedOffsetAsync(new TopicPartition(topic, 0)).ConfigureAwait(false);
                    committedValue = committed;
                    break;
                }
                catch (IOException ex) when (attempt < 2)
                {
                    TestContext.Current?.OutputWriter?.WriteLine($"GetCommittedOffset retry {attempt + 1}: IOException caught: {ex.Message}");
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }

            await Assert.That(committedValue).IsNotNull();
            await Assert.That(committedValue!.Value).IsGreaterThanOrEqualTo(2);
        }
    }

    [Test]
    public async Task OffsetCommitMode_Auto_WithManualOffsetStore_CommitsOnlyStoredOffset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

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
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithAutoCommitInterval(TimeSpan.FromMilliseconds(100))
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithOffsetCommitMode(OffsetCommitMode.Auto)
            .WithAutoOffsetStore(false)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        using var consumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), consumeCts.Token).ConfigureAwait(false);
        ConsumeResult<string, string>? second = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), consumeCts.Token).ConfigureAwait(false);

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsNotNull();
        consumer.StoreOffset(first!.Value);

        var tp = new TopicPartition(topic, 0);
        using var commitCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        long? committedOffset = null;
        while (!commitCts.Token.IsCancellationRequested)
        {
            try
            {
                long? committed = await consumer.GetCommittedOffsetAsync(tp).ConfigureAwait(false);
                if (committed is not null)
                {
                    committedOffset = committed;
                    break;
                }
            }
            catch (IOException ex)
            {
                TestContext.Current?.OutputWriter?.WriteLine($"Manual offset store polling: IOException caught, retrying: {ex.Message}");
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        await Assert.That(committedOffset).IsEqualTo(1);
    }

    [Test]
    public async Task StoreOffsets_MultiplePartitions_StagesLocallyThenCommitsBatch()
    {
        const int partitionCount = 3;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: partitionCount).ConfigureAwait(false);
        string groupId = $"batch-store-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("batch-store-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int partition = 0; partition < partitionCount; partition++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition,
                Key = $"key-{partition}",
                Value = $"value-{partition}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("batch-store-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetStore(false)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Subscribe(topic);

        var consumed = new List<ConsumeResult<string, string>>(partitionCount);
        using var consumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (consumed.Count < partitionCount)
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), consumeCts.Token)
                .ConfigureAwait(false);
            await Assert.That(result).IsNotNull();
            consumed.Add(result!.Value);
        }

        TopicPartitionOffset[] offsets = consumed
            .Select(static result => new TopicPartitionOffset(
                result.Topic,
                result.Partition,
                checked(result.Offset + 1),
                result.LeaderEpoch ?? -1))
            .ToArray();
        consumer.StoreOffsets(offsets);

        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("batch-store-admin")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        IReadOnlyDictionary<TopicPartition, long> beforeCommit = await admin.ListConsumerGroupOffsetsAsync(groupId).ConfigureAwait(false);
        await Assert.That(beforeCommit).IsEmpty();

        await consumer.CommitAsync(CancellationToken.None).ConfigureAwait(false);

        IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync(groupId).ConfigureAwait(false);
        await Assert.That(committed).Count().IsEqualTo(partitionCount);
        foreach (TopicPartitionOffset offset in offsets)
        {
            await Assert.That(committed[new TopicPartition(offset.Topic, offset.Partition)])
                .IsEqualTo(offset.Offset);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task GroupConsumer_SeekAndStoreForPartitionMovedToAnotherMember_DoNotRewindItsCommit(
        CancellationToken cancellationToken)
    {
        // Seek and StoreOffset do not check ownership. A group member that seeks or stores an
        // offset for a partition another member now owns must not commit it over that member's
        // progress, neither with CommitAsync() nor when it closes.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2).ConfigureAwait(false);
        string groupId = $"moved-partition-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        for (int partition = 0; partition < 2; partition++)
        {
            for (int index = 0; index < 3; index++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = partition,
                    Key = "key",
                    Value = $"value-{partition}-{index}"
                }, cancellationToken).ConfigureAwait(false);
            }
        }

        IKafkaConsumer<string, string> first = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await using IKafkaConsumer<string, string> second = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        try
        {
            first.Subscribe(topic);
            for (int consumed = 0; consumed < 6;)
            {
                if (await first.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false) is not null)
                {
                    consumed++;
                }
            }

            await first.CommitAsync(cancellationToken).ConfigureAwait(false);

            // The second member takes one partition; both keep polling so the revocation completes.
            second.Subscribe(topic);
            while (first.Assignment.Count != 1 || second.Assignment.Count != 1)
            {
                await first.ConsumeOneAsync(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                await second.ConsumeOneAsync(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            }

            TopicPartition moved = second.Assignment.Single();
            await Assert.That(first.Assignment.Contains(moved)).IsFalse();

            first.Seek(new TopicPartitionOffset(moved.Topic, moved.Partition, 0));
            await first.CommitAsync(cancellationToken).ConfigureAwait(false);
            first.StoreOffset(new TopicPartitionOffset(moved.Topic, moved.Partition, 1));
        }
        finally
        {
            // Close commits stored offsets too.
            await first.DisposeAsync().ConfigureAwait(false);
        }

        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync(groupId, cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(committed[new TopicPartition(topic, 0)]).IsEqualTo(3);
        await Assert.That(committed[new TopicPartition(topic, 1)]).IsEqualTo(3);
    }
}
