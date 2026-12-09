using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Integration tests for offset management edge cases.
/// Verifies out-of-order commits, commit-ahead-of-consumed, AutoOffsetReset.None behavior,
/// empty commit list handling, and uncommitted offset retrieval.
/// </summary>
[Category("Offsets")]
public sealed class OffsetManagementEdgeCaseTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task CommitLaterOffset_ThenEarlierOffset_LastCommitWins()
    {
        // Kafka stores the last committed offset — committing an earlier offset overwrites the later one
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-offset-order")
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

        // Consume all messages and commit offset 7
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-offset-order-1")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            var consumed = new List<ConsumeResult<string, string>>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                consumed.Add(msg);
                if (consumed.Count >= 10)
                {
                    break;
                }
            }

            // Commit offset 7 first
            await consumer1.CommitAsync([new TopicPartitionOffset(topic, 0, 7)]);

            // Then commit offset 3 — this should overwrite
            await consumer1.CommitAsync([new TopicPartitionOffset(topic, 0, 3)]);
        }

        // Act - new consumer should start from offset 3 (last committed)
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-offset-order-2")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts2.Token);

        // Assert - should resume from offset 3
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(3);
        await Assert.That(result.Value.Value).IsEqualTo("value-3");
    }

    [Test]
    public async Task CommitAheadOfConsumed_SkipsMessages()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-commit-ahead")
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

        // Commit offset 5 without consuming any messages
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-commit-ahead-1")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Subscribe(topic);

            // Consume one message to join group and get assignment
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await consumer1.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts.Token);

            // Commit ahead — skip to offset 5
            await consumer1.CommitAsync([new TopicPartitionOffset(topic, 0, 5)]);
        }

        // Act - new consumer should start from committed offset 5
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-commit-ahead-2")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts2.Token);

        // Assert - messages 0-4 skipped
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(5);
        await Assert.That(result.Value.Value).IsEqualTo("value-5");
    }

    [Test]
    public async Task AutoOffsetResetNone_InvalidOffset_Throws()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-reset-none")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        // Act - manual assignment with AutoOffsetReset.None and invalid offset
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-reset-none")
            .WithAutoOffsetReset(AutoOffsetReset.None)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        // Seek to an offset that doesn't exist
        consumer.Seek(new TopicPartitionOffset(topic, 0, 999999));

        // Assert - should throw since AutoOffsetReset.None doesn't recover
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
            {
                // Should throw before yielding
            }
        }).Throws<KafkaException>();
    }

    [Test]
    [Arguments(AutoOffsetReset.Latest)]
    [Arguments(AutoOffsetReset.Earliest)]
    [Arguments(AutoOffsetReset.None)]
    public async Task ManualAssignment_WithGroup_ResumesFromCommittedOffset(AutoOffsetReset autoOffsetReset)
    {
        // Issue #3791: a manually assigned partition without an explicit position must start from
        // the group's committed offset, not from AutoOffsetReset.
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        var tp = new TopicPartition(topic, 0);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-manual-resume")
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

        // Consume offsets 0..3 under manual assignment and commit position 4
        await using (IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-manual-resume-1")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
        {
            consumer1.Assign(tp);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            int consumed = 0;
            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts.Token))
            {
                await Assert.That(msg.Offset).IsEqualTo(consumed);
                if (++consumed >= 4)
                {
                    break;
                }
            }

            await consumer1.CommitAsync([new TopicPartitionOffset(topic, 0, 4)]);
        }

        // A new consumer of the same group, manually assigned without a position, resumes at 4
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-manual-resume-2")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(autoOffsetReset)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // An unset offset (Confluent's Offset.Unset) leaves the position to initialization
        consumer2.IncrementalAssign([new TopicPartitionOffset(topic, 0, -1001)]);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts2.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(4);
        await Assert.That(result.Value.Value).IsEqualTo("value-4");
    }

    [Test]
    public async Task ManualAssignment_WithGroup_NoCommittedOffset_UsesAutoOffsetReset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-manual-no-commit")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-0",
            Value = "value-0"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-manual-no-commit")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task GetCommittedOffset_Uncommitted_ReturnsNull()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-uncommitted-offset")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Trigger group join
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), cts.Token);

        // Act - get committed offset without ever committing
        long? committed = await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0));

        // Assert - should be null (no committed offset)
        await Assert.That(committed).IsNull();
    }

    [Test]
    public async Task CommitSpecificOffset_ThenGetCommitted_ReturnsExact()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-commit-get")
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
            .WithClientId("test-consumer-commit-get")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Consume some messages
        var consumed = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            consumed.Add(msg);
            if (consumed.Count >= 3)
            {
                break;
            }
        }

        // Act - commit specific offset
        await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 3)]);

        long? committed = await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0));

        // Assert
        await Assert.That(committed).IsEqualTo(3);
    }

    [Test]
    public async Task CommitAsync_InvalidExplicitOffset_ThrowsAndLeavesCommittedOffsetUnchanged()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-commit-invalid")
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
            .WithClientId("test-consumer-commit-invalid")
            .WithGroupId(groupId)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts.Token);

        var tp = new TopicPartition(topic, 0);
        await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 3)]);

        // Act - the SeekToEnd (-1) and SeekToBeginning (-2) sentinels must never reach the broker,
        // even next to a valid entry, because a restarted consumer would read them as "no offset"
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            consumer.CommitAsync([new TopicPartitionOffset(topic, 0, TopicPartitionTimestamp.Latest)]).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            consumer.CommitAsync(
            [
                new TopicPartitionOffset(topic, 0, 4),
                new TopicPartitionOffset(topic, 0, TopicPartitionTimestamp.Earliest)
            ]).AsTask());

        // Assert - the group's committed offset is still the last valid commit.
        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> committed = await consumer.GetCommittedOffsetsAsync([tp]);
        await Assert.That(committed[tp].Offset).IsEqualTo(3);
    }

    [Test]
    [Arguments(OffsetCommitMode.Manual)]
    [Arguments(OffsetCommitMode.Auto)]
    public async Task SeekToEnd_ReadWithoutRecord_CommitsEndOffset(OffsetCommitMode commitMode)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        await using (IKafkaConsumer<string, string> consumer = await CreateConsumerAsync())
        {
            consumer.Partitions.Assign(partition);
            await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 1)]);

            consumer.Positions.SeekToEnd(partition);
            ConsumeResult<string, string>? skipped = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5));
            await Assert.That(skipped).IsNull();
            await Assert.That(consumer.Positions.GetPosition(partition)).IsEqualTo(3);

            // In automatic mode, closing the consumer commits.
            if (commitMode == OffsetCommitMode.Manual)
            {
                await consumer.CommitAsync();
            }
        }

        await using IKafkaConsumer<string, string> next = await CreateConsumerAsync();
        next.Partitions.Assign(partition);
        await Assert.That(await next.Positions.GetCommittedOffsetAsync(partition)).IsEqualTo(3);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-3",
            Value = "value-3"
        }, CancellationToken.None);
        ConsumeResult<string, string>? record = await next.ConsumeOneAsync(TimeSpan.FromSeconds(20));
        await Assert.That(record!.Value.Offset).IsEqualTo(3);

        async Task<IKafkaConsumer<string, string>> CreateConsumerAsync()
        {
            return await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(groupId)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithOffsetCommitMode(commitMode)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetPosition_AfterSeekToBeginningOrEnd_NeverReturnsSentinel(bool seekToEnd)
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-position-sentinel")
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
            .WithClientId("test-consumer-position-sentinel")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        int consumedCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
        {
            if (++consumedCount >= 5)
            {
                break;
            }
        }

        await Assert.That(consumer.GetPosition(tp)).IsEqualTo(5);

        // Act
        if (seekToEnd)
        {
            consumer.SeekToEnd(tp);
        }
        else
        {
            consumer.SeekToBeginning(tp);
        }

        // Assert - before a fetch resolves the seek the position is unknown (null); a background
        // prefetch may already have resolved it, but the -1/-2 sentinel is never returned
        long expectedResolved = seekToEnd ? 5L : 0L;
        long? unresolved = consumer.GetPosition(tp);
        await Assert.That(unresolved is null || unresolved == expectedResolved).IsTrue();

        if (seekToEnd)
        {
            // Nothing past the end: the poll times out, but its fetch resolves the seek
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), cts.Token);
            await Assert.That(result).IsNull();
        }
        else
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts.Token);
            await Assert.That(result).IsNotNull();
            await Assert.That(result!.Value.Offset).IsEqualTo(0);
            expectedResolved = 1;
        }

        await Assert.That(consumer.GetPosition(tp)).IsEqualTo(expectedResolved);
    }

    [Test]
    public async Task Position_TracksConsumedOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-position")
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
            .WithClientId("test-consumer-position")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        // Act - consume 3 messages
        int count = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
        {
            count++;
            if (count >= 3)
            {
                break;
            }
        }

        long? position = consumer.GetPosition(new TopicPartition(topic, 0));

        // Assert - position should be 3 (next offset to consume)
        await Assert.That(position).IsEqualTo(3);
    }

    [Test]
    public async Task SeekToBeginning_AfterConsuming_Replays()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-seek-replay")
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
            .WithClientId("test-consumer-seek-replay")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Consume all 5 messages
        var firstPass = new List<ConsumeResult<string, string>>();
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts1.Token))
        {
            firstPass.Add(msg);
            if (firstPass.Count >= 5)
            {
                break;
            }
        }

        await Assert.That(firstPass.Count).IsEqualTo(5);

        // Act - seek back to beginning
        consumer.SeekToBeginning(tp);

        // Consume again
        var secondPass = new List<ConsumeResult<string, string>>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts2.Token))
        {
            secondPass.Add(msg);
            if (secondPass.Count >= 5)
            {
                break;
            }
        }

        // Assert - should replay all messages from offset 0
        await Assert.That(secondPass.Count).IsEqualTo(5);
        await Assert.That(secondPass[0].Offset).IsEqualTo(0);
        await Assert.That(secondPass[0].Value).IsEqualTo("value-0");
    }

    [Test]
    public async Task AutoOffsetResetLatest_ConsumesOnlyNewMessages()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-seek-end")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        const int ExistingRecordCount = 5;
        for (int i = 0; i < ExistingRecordCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-old-{i}",
                Value = $"value-old-{i}"
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-seek-end")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Latest)
            .WithPartitionEof()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(cts.Token).GetAsyncEnumerator();

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.IsPartitionEof).IsTrue();
        await Assert.That(records.Current.Offset).IsEqualTo(ExistingRecordCount);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-new",
            Value = "value-new"
        }, cts.Token);

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        ConsumeResult<string, string> received = records.Current;
        await Assert.That(received.IsPartitionEof).IsFalse();
        await Assert.That(received.Offset).IsEqualTo(ExistingRecordCount);
        await Assert.That(received.Key).IsEqualTo("key-new");
        await Assert.That(received.Value).IsEqualTo("value-new");
    }
}
