using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for the Kafka consumer.
/// </summary>
[Category("Consumer")]
public class ConsumerTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private sealed class CallbackOnceStringDeserializer : IDeserializer<string>
    {
        private Action? _callback;

        public int CallbackCount
        {
            get; private set;
        }

        public void SetCallback(Action callback)
        {
            _callback = callback;
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            string value = Serializers.String.Deserialize(data, context);
            Action? callback = Interlocked.Exchange(ref _callback, null);
            if (callback is not null)
            {
                CallbackCount++;
                callback();
            }

            return value;
        }
    }

    [Test]
    public async Task Consumer_SubscribeAndConsume_ReceivesMessages()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce a message first
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "test-key",
            Value = "test-value"
        }, CancellationToken.None);

        // Act - consume
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Topic).IsEqualTo(topic);
        await Assert.That(r.Key).IsEqualTo("test-key");
        await Assert.That(r.Value).IsEqualTo("test-value");
    }

    [Test]
    public async Task Consumer_AutoOffsetResetEarliest_ConsumesFromBeginning()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce messages first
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
            }, CancellationToken.None);
        }

        // Act - new consumer with earliest should see all messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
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

        // Assert - should have all 3 messages starting from offset 0
        await Assert.That(messages).Count().IsEqualTo(3);
        await Assert.That(messages[0].Offset).IsEqualTo(0);
        await Assert.That(messages[0].Value).IsEqualTo("value-0");
    }

    [Test]
    public async Task Consumer_ManualAssignment_ConsumesFromAssignedPartition()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        // Produce messages to specific partitions
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "partition-1-message",
            Partition = 1
        }, CancellationToken.None);

        // Act - manually assign only partition 1
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 1));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Partition).IsEqualTo(1);
        await Assert.That(r.Value).IsEqualTo("partition-1-message");
    }

    [Test]
    public async Task Consumer_SeekToOffset_ConsumesFromSpecifiedOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce multiple messages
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
            }, CancellationToken.None);
        }

        // Act - seek to offset 3
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));
        consumer.Seek(new TopicPartitionOffset(topic, 0, 3));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert - should get message at offset 3
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Offset).IsEqualTo(3);
        await Assert.That(r.Value).IsEqualTo("value-3");
    }

    [Test]
    public async Task Consumer_SeekDuringDeserialization_DropsStaleRecordAndResumesAtOffset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var partition = new TopicPartition(topic, 0);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("seek-during-deserialization-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition.Partition,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        var deserializer = new CallbackOnceStringDeserializer();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("seek-during-deserialization-consumer")
            .WithValueDeserializer(deserializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(partition);
        consumer.Seek(new TopicPartitionOffset(topic, partition.Partition, 0));
        deserializer.SetCallback(
            () => consumer.Seek(new TopicPartitionOffset(topic, partition.Partition, 3)));

        var consumed = new List<ConsumeResult<string, string>>(2);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cancellation.Token))
        {
            consumed.Add(result);
            if (consumed.Count == 2)
            {
                break;
            }
        }

        await Assert.That(deserializer.CallbackCount).IsEqualTo(1);
        await Assert.That(consumed).Count().IsEqualTo(2);
        await Assert.That(consumed[0].Offset).IsEqualTo(3);
        await Assert.That(consumed[0].Value).IsEqualTo("value-3");
        await Assert.That(consumed[1].Offset).IsEqualTo(4);
        await Assert.That(consumed[1].Value).IsEqualTo("value-4");
    }

    [Test]
    public async Task Consumer_ConsumeOneSeekDuringDeserialization_ResumesAtRequestedOffset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var partition = new TopicPartition(topic, 0);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("consume-one-reentrant-seek-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition.Partition,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        var deserializer = new CallbackOnceStringDeserializer();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("consume-one-reentrant-seek-consumer")
            .WithValueDeserializer(deserializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(partition);
        consumer.Seek(new TopicPartitionOffset(topic, partition.Partition, 0));
        deserializer.SetCallback(
            () => consumer.Seek(new TopicPartitionOffset(topic, partition.Partition, 3)));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellation.Token);

        await Assert.That(deserializer.CallbackCount).IsEqualTo(1);
        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Offset).IsEqualTo(3);
        await Assert.That(consumed.Value.Value).IsEqualTo("value-3");
    }

    [Test]
    public async Task Consumer_SeekDuringFailedDeserialization_PreservesRequestedOffset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var partition = new TopicPartition(topic, 0);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("seek-during-failed-deserialization-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition.Partition,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        var deserializer = new CallbackOnceStringDeserializer();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("seek-during-failed-deserialization-consumer")
            .WithValueDeserializer(deserializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(partition);
        consumer.Seek(new TopicPartitionOffset(topic, partition.Partition, 0));
        deserializer.SetCallback(() =>
        {
            consumer.Seek(new TopicPartitionOffset(topic, partition.Partition, 3));
            throw new InvalidOperationException("Expected deserializer failure.");
        });

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cancellation.Token))
            {
            }
        }).Throws<RecordDeserializationException>();

        ConsumeResult<string, string>? consumed = null;
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cancellation.Token))
        {
            consumed = result;
            break;
        }

        await Assert.That(deserializer.CallbackCount).IsEqualTo(1);
        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Offset).IsEqualTo(3);
        await Assert.That(consumed.Value.Value).IsEqualTo("value-3");
    }

    [Test]
    public async Task Consumer_SeekToBeginning_ConsumesFromStart()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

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
            }, CancellationToken.None);
        }

        // Act
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);
        consumer.SeekToBeginning(tp);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task Consumer_SeekToBeginningWithoutPartitions_ReplaysEveryAssignedPartition()
    {
        const int PartitionCount = 3;
        const int RecordsPerPartition = 2;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        var expected = new List<TopicPartitionOffset>();
        for (int partition = 0; partition < PartitionCount; partition++)
        {
            for (int offset = 0; offset < RecordsPerPartition; offset++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = partition,
                    Value = $"value-{partition}-{offset}"
                }, CancellationToken.None);
                expected.Add(new TopicPartitionOffset(topic, partition, offset));
            }
        }

        // Latest: only the explicit seek can return the existing records after the first pass.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Latest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(Enumerable.Range(0, PartitionCount)
            .Select(partition => new TopicPartition(topic, partition))
            .ToArray());

        for (int pass = 0; pass < 2; pass++)
        {
            consumer.SeekToBeginning();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var consumed = new List<TopicPartitionOffset>();
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(timeout.Token))
            {
                consumed.Add(new TopicPartitionOffset(record.Topic, record.Partition, record.Offset));
                if (consumed.Count == expected.Count)
                {
                    break;
                }
            }

            await Assert.That(consumed).IsEquivalentTo(expected, EqualityComparer<TopicPartitionOffset>.Default);
        }
    }

    [Test]
    public async Task Consumer_SeekToBeginningAfterDeleteRecords_ConsumesFromLogStartOffset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var tp = new TopicPartition(topic, 0);
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .WithAcks(Acks.All)
                         .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                         .BuildAsync())
        {
            for (int i = 0; i < 5; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-{i}",
                    Value = $"value-{i}"
                }, CancellationToken.None);
            }
        }

        await using (Admin.IAdminClient admin = Kafka.CreateAdminClient()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                         .Build())
        {
            IReadOnlyDictionary<TopicPartition, long> deleted = await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long>
            {
                [tp] = 2
            });
            await Assert.That(deleted[tp]).IsEqualTo(2);
        }

        // AutoOffsetReset.Latest: a seek to offset 0 (below the log start offset) would be reset to
        // the end of the partition and skip the retained records.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Latest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(tp);
        consumer.SeekToBeginning(tp);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(2);
        await Assert.That(result.Value.Value).IsEqualTo("value-2");
    }

    [Test]
    public async Task Consumer_ManualCommit_CommitsOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce message
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1"
        }, CancellationToken.None);

        // Act - consume and commit
        await using IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-1")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000)) // Short timeout for faster rebalance
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer1.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer1.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(result).IsNotNull();

        // Commit the offset
        await consumer1.CommitAsync();

        // Close first consumer
        await consumer1.DisposeAsync();

        // Produce another message
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key2",
            Value = "value2"
        }, CancellationToken.None);

        // Act - new consumer should start after committed offset
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-2")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000)) // Short timeout for faster rebalance
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result2 = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token);

        // Assert - should get second message (first was committed)
        await Assert.That(result2).IsNotNull();
        await Assert.That(result2!.Value.Value).IsEqualTo("value2");
    }

    [Test]
    public async Task Consumer_CommitSpecificOffsets_CommitsCorrectly()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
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
            }, CancellationToken.None);
        }

        // Act - consume some and commit specific offset
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Consume 3 messages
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

        // Commit offset 3 (next message to consume)
        await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 3)]);

        // Get committed offset
        long? committed = await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0));

        // Assert
        await Assert.That(committed).IsEqualTo(3);
    }

    [Test]
    public async Task Consumer_ConsumeWithHeaders_ReceivesHeaders()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Produce message with headers
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var headers = new Headers
        {
            { "header1", "headerValue1"u8.ToArray() },
            { "header2", "headerValue2"u8.ToArray() }
        };

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1",
            Headers = headers
        }, CancellationToken.None);

        // Act
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        // >= 2 because TUnit's ActivityListener may inject a traceparent header
        await Assert.That(r.Headers.Count).IsGreaterThanOrEqualTo(2);

        Header header1 = r.Headers.FirstOrDefault(h => h.Key == "header1");
        await Assert.That(header1.Key).IsNotNull();
        await Assert.That(System.Text.Encoding.UTF8.GetString(header1.Value.Span)).IsEqualTo("headerValue1");
    }

    [Test]
    public async Task ConsumeBatchAsync_TryGetHeader_ReadsBorrowedHeadersDuringBatch()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = new Headers
            {
                { "ce_id", "benchmark"u8.ToArray() },
                { "ce_null", (byte[]?)null }
            }
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(new TopicPartition(topic, 0));
        consumer.Seek(new TopicPartitionOffset(topic, 0, 0));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync(cancellation.Token).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ConsumeResult<string, string> record = batches.Current.Single();
        bool hasId = record.TryGetHeader("ce_id", out Header id);
        string? idValue = id.GetValueAsString();
        bool hasNull = record.TryGetHeader("ce_null", out Header nullHeader);
        bool hasMissing = record.TryGetHeader("attempts", out _);

        await Assert.That(hasId).IsTrue();
        await Assert.That(idValue).IsEqualTo("benchmark");
        await Assert.That(hasNull).IsTrue();
        await Assert.That(nullHeader.IsValueNull).IsTrue();
        await Assert.That(hasMissing).IsFalse();
    }

    [Test]
    public async Task Consumer_PauseAndResume_WorksCorrectly()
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
            Key = "key1",
            Value = "value1"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act - pause
        consumer.Pause(tp);

        // Assert
        await Assert.That(consumer.Paused.Contains(tp)).IsTrue();

        // Act - resume
        consumer.Resume(tp);

        // Assert
        await Assert.That(consumer.Paused.Contains(tp)).IsFalse();
    }

    [Test]
    public async Task ConsumeAsync_PauseSuppressesPrefetchedRecordsUntilResume()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        var pausedPartition = new TopicPartition(topic, 0);
        var activePartition = new TopicPartition(topic, 1);
        await using IKafkaProducer<string, string> producer = await CreatePauseTestProducerAsync();
        await ProducePauseTestRecordsAsync(producer, topic, partition: 0, start: 0, count: 3);
        await using IKafkaConsumer<string, string> consumer = await CreatePauseTestConsumerAsync();
        consumer.Assign(pausedPartition, activePartition);
        consumer.Seek(new TopicPartitionOffset(topic, 0, 0));
        consumer.Seek(new TopicPartitionOffset(topic, 1, 0));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(cancellation.Token).GetAsyncEnumerator();

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Partition).IsEqualTo(0);
        await Assert.That(records.Current.Offset).IsEqualTo(0);

        consumer.Pause(pausedPartition);
        await ProducePauseTestRecordsAsync(producer, topic, partition: 1, start: 100, count: 1);

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Partition).IsEqualTo(1);
        await Assert.That(records.Current.Offset).IsEqualTo(0);

        consumer.Resume(pausedPartition);

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Partition).IsEqualTo(0);
        await Assert.That(records.Current.Offset).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumeOneAsync_PauseSuppressesPrefetchedRecordsUntilResume()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        var pausedPartition = new TopicPartition(topic, 0);
        var activePartition = new TopicPartition(topic, 1);
        await using IKafkaProducer<string, string> producer = await CreatePauseTestProducerAsync();
        await ProducePauseTestRecordsAsync(producer, topic, partition: 0, start: 0, count: 3);
        await using IKafkaConsumer<string, string> consumer = await CreatePauseTestConsumerAsync();
        consumer.Assign(pausedPartition, activePartition);
        consumer.Seek(new TopicPartitionOffset(topic, 0, 0));
        consumer.Seek(new TopicPartitionOffset(topic, 1, 0));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellation.Token);
        await Assert.That(first).IsNotNull();
        await Assert.That(first!.Value.Partition).IsEqualTo(0);
        await Assert.That(first.Value.Offset).IsEqualTo(0);

        consumer.Pause(pausedPartition);
        await ProducePauseTestRecordsAsync(producer, topic, partition: 1, start: 100, count: 1);

        ConsumeResult<string, string>? active = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellation.Token);
        await Assert.That(active).IsNotNull();
        await Assert.That(active!.Value.Partition).IsEqualTo(1);
        await Assert.That(active.Value.Offset).IsEqualTo(0);

        consumer.Resume(pausedPartition);

        ConsumeResult<string, string>? resumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellation.Token);
        await Assert.That(resumed).IsNotNull();
        await Assert.That(resumed!.Value.Partition).IsEqualTo(0);
        await Assert.That(resumed.Value.Offset).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumeBatchAsync_PauseSuppressesPrefetchedRecordsUntilResume()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        var pausedPartition = new TopicPartition(topic, 0);
        var activePartition = new TopicPartition(topic, 1);
        await using IKafkaProducer<string, string> producer = await CreatePauseTestProducerAsync();
        await ProducePauseTestRecordsAsync(producer, topic, partition: 0, start: 0, count: 3);
        await using IKafkaConsumer<string, string> consumer = await CreatePauseTestConsumerAsync(maxPollRecords: 1);
        consumer.Assign(pausedPartition, activePartition);
        consumer.Seek(new TopicPartitionOffset(topic, 0, 0));
        consumer.Seek(new TopicPartitionOffset(topic, 1, 0));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync(cancellation.Token).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ConsumeResult<string, string> first = batches.Current.Single();
        await Assert.That(batches.Current.Partition).IsEqualTo(0);
        await Assert.That(first.Offset).IsEqualTo(0);

        consumer.Pause(pausedPartition);
        await ProducePauseTestRecordsAsync(producer, topic, partition: 1, start: 100, count: 1);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.Partition).IsEqualTo(1);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(0);

        consumer.Resume(pausedPartition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.Partition).IsEqualTo(0);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumeBatchAsync_PauseDuringDeserialization_RedeliversAfterResume()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var partition = new TopicPartition(topic, 0);
        await using IKafkaProducer<string, string> producer = await CreatePauseTestProducerAsync();
        await ProducePauseTestRecordsAsync(producer, topic, partition: 0, start: 0, count: 2);
        var deserializer = new CallbackOnceStringDeserializer();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("pause-during-batch-deserialization-consumer")
            .WithQueuedMinMessages(100)
            .WithValueDeserializer(deserializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(partition);
        consumer.Seek(new TopicPartitionOffset(topic, 0, 0));
        deserializer.SetCallback(() => consumer.Pause(partition));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync(cancellation.Token).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using (ConsumeBatch<string, string>.Enumerator interrupted = batches.Current.GetEnumerator())
        {
            await Assert.That(interrupted.MoveNext()).IsFalse();
        }

        await Assert.That(deserializer.CallbackCount).IsEqualTo(1);
        consumer.Resume(partition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using ConsumeBatch<string, string>.Enumerator redelivered = batches.Current.GetEnumerator();
        await Assert.That(redelivered.MoveNext()).IsTrue();
        await Assert.That(redelivered.Current.Offset).IsEqualTo(0L);
        await Assert.That(redelivered.Current.Value).IsEqualTo("value-0");
    }

    [Test]
    public async Task ConsumeRawBatchAsync_PauseSuppressesPrefetchedRecordsUntilResume()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        var pausedPartition = new TopicPartition(topic, 0);
        var activePartition = new TopicPartition(topic, 1);
        await using IKafkaProducer<string, string> producer = await CreatePauseTestProducerAsync();
        await ProducePauseTestRecordsAsync(producer, topic, partition: 0, start: 0, count: 3);
        await using IKafkaConsumer<string, string> consumer = await CreatePauseTestConsumerAsync(maxPollRecords: 1);
        consumer.Assign(pausedPartition, activePartition);
        consumer.Seek(new TopicPartitionOffset(topic, 0, 0));
        consumer.Seek(new TopicPartitionOffset(topic, 1, 0));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync(cancellation.Token).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ConsumeRawRecord first = batches.Current.Single();
        await Assert.That(batches.Current.Partition).IsEqualTo(0);
        await Assert.That(first.Offset).IsEqualTo(0);

        consumer.Pause(pausedPartition);
        await ProducePauseTestRecordsAsync(producer, topic, partition: 1, start: 100, count: 1);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.Partition).IsEqualTo(1);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(0);

        consumer.Resume(pausedPartition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.Partition).IsEqualTo(0);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(1);
    }

    private ValueTask<IKafkaProducer<string, string>> CreatePauseTestProducerAsync()
    {
        return Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("pause-prefetch-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
    }

    private ValueTask<IKafkaConsumer<string, string>> CreatePauseTestConsumerAsync(
        int maxPollRecords = int.MaxValue)
    {
        return Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("pause-prefetch-consumer")
            .WithQueuedMinMessages(100)
            .WithMaxPollRecords(maxPollRecords)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
    }

    private static async Task ProducePauseTestRecordsAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        int partition,
        int start,
        int count)
    {
        for (int i = start; i < start + count; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }
    }

    [Test]
    public async Task Consumer_Unsubscribe_ClearsSubscription()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Act
        consumer.Subscribe(topic);
        await Assert.That(consumer.Subscription.Contains(topic)).IsTrue();

        consumer.Unsubscribe();

        // Assert
        await Assert.That(consumer.Subscription).IsEmpty();
    }

    [Test]
    public async Task Consumer_MultipleTopicSubscription_ConsumesFromAll()
    {
        // Arrange
        string topic1 = await KafkaContainer.CreateTestTopicAsync();
        string topic2 = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic1,
            Key = "key1",
            Value = "from-topic1"
        }, CancellationToken.None);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic2,
            Key = "key2",
            Value = "from-topic2"
        }, CancellationToken.None);

        // Act
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic1, topic2);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 2)
            {
                break;
            }
        }

        // Assert
        await Assert.That(messages).Count().IsEqualTo(2);
        var topics = messages.Select(m => m.Topic).Distinct().ToList();
        await Assert.That(topics).Contains(topic1);
        await Assert.That(topics).Contains(topic2);
    }

    [Test]
    public async Task Consumer_GetPosition_ReturnsCurrentPosition()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key1",
            Value = "value1"
        }, CancellationToken.None);

        // Act
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // After consuming, position should be 1 (next offset to consume)
        long? position = consumer.GetPosition(new TopicPartition(topic, 0));

        // Assert
        await Assert.That(position).IsEqualTo(1);
    }

    [Test]
    public async Task Consumer_SeekToEnd_SkipsExistingMessages()
    {
        // Arrange - produce messages first
        const int ExistingMessageCount = 5;
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < ExistingMessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"old-key-{i}",
                Value = $"old-value-{i}"
            }, CancellationToken.None);
        }

        // Act - create consumer, assign, and seek past the existing messages
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithPartitionEof()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);
        consumer.SeekToEnd(tp);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeResult<string, string>> results = consumer.ConsumeAsync(cts.Token).GetAsyncEnumerator();

        // EOF confirms the broker resolved SeekToEnd and fetched at that boundary.
        await Assert.That(await results.MoveNextAsync()).IsTrue();
        await Assert.That(results.Current.IsPartitionEof).IsTrue();
        await Assert.That(results.Current.Offset).IsEqualTo(ExistingMessageCount);

        // Produce only after the boundary is observed.
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "new-key",
            Value = "new-value"
        }, CancellationToken.None);

        // Assert - should get the new message, not the old ones
        await Assert.That(await results.MoveNextAsync()).IsTrue();
        await Assert.That(results.Current.IsPartitionEof).IsFalse();
        await Assert.That(results.Current.Offset).IsEqualTo(ExistingMessageCount);
        await Assert.That(results.Current.Key).IsEqualTo("new-key");
        await Assert.That(results.Current.Value).IsEqualTo("new-value");
    }

    [Test]
    public async Task Consumer_ReplayMessages_SeekBackAfterConsuming()
    {
        // This tests the common "replay" scenario where a consumer
        // consumes messages, then seeks back to replay them

        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 5 messages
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
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act - consume all 5 messages
        var firstPassMessages = new List<string>();
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts1.Token))
        {
            firstPassMessages.Add(msg.Value);
            if (firstPassMessages.Count >= 5)
            {
                break;
            }
        }

        // Verify we consumed all 5
        await Assert.That(firstPassMessages.Count).IsEqualTo(5);

        // Now seek back to beginning for replay
        consumer.SeekToBeginning(tp);

        // Consume again - should get same 5 messages
        var replayMessages = new List<string>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts2.Token))
        {
            replayMessages.Add(msg.Value);
            if (replayMessages.Count >= 5)
            {
                break;
            }
        }

        // Assert - replay should match first pass
        await Assert.That(replayMessages.Count).IsEqualTo(5);
        for (int i = 0; i < 5; i++)
        {
            await Assert.That(replayMessages[i]).IsEqualTo(firstPassMessages[i]);
        }
    }

    [Test]
    public async Task Consumer_SeekToBeginningInsideConsumeLoop_ReplaysWithoutError()
    {
        // Seeking from user code at the yield point of an active ConsumeAsync loop
        // clears the fetch buffer while the iterator is reading from it. This must
        // invalidate the in-flight fetch cleanly and resume from the seeked position,
        // not crash on disposed pooled buffers.

        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        const int MessageCount = 10;
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // ForHighThroughput enables prefetching, which exercises the same
        // fetch-buffer path the stress tests hit.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .ForHighThroughput()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act - consume one full pass, seek without leaving the loop, consume a second pass
        var offsets = new List<long>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cts.Token))
        {
            offsets.Add(record.Offset);

            if (offsets.Count == MessageCount)
            {
                consumer.SeekToBeginning(tp);
            }
            else if (offsets.Count == MessageCount * 2)
            {
                break;
            }
        }

        // Assert - both passes read offsets 0..9 in order
        await Assert.That(offsets.Count).IsEqualTo(MessageCount * 2);
        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(offsets[i]).IsEqualTo(i);
            await Assert.That(offsets[MessageCount + i]).IsEqualTo(i);
        }
    }

    [Test]
    public async Task Consumer_SeekToSpecificOffset_ReplaysFromThatPoint()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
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

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act - consume first 5 messages
        var consumed = new List<ConsumeResult<string, string>>();
        consumer.Seek(new TopicPartitionOffset(topic, 0, 0));

        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts1.Token))
        {
            consumed.Add(msg);
            if (consumed.Count >= 5)
            {
                break;
            }
        }

        // Verify position is now 5
        long? position = consumer.GetPosition(tp);
        await Assert.That(position).IsEqualTo(5);

        // Seek back to offset 2
        consumer.Seek(new TopicPartitionOffset(topic, 0, 2));

        // Consume 3 messages starting from offset 2
        var replayed = new List<ConsumeResult<string, string>>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts2.Token))
        {
            replayed.Add(msg);
            if (replayed.Count >= 3)
            {
                break;
            }
        }

        // Assert - should get messages at offsets 2, 3, 4
        await Assert.That(replayed.Count).IsEqualTo(3);
        await Assert.That(replayed[0].Offset).IsEqualTo(2);
        await Assert.That(replayed[0].Value).IsEqualTo("value-2");
        await Assert.That(replayed[1].Offset).IsEqualTo(3);
        await Assert.That(replayed[2].Offset).IsEqualTo(4);
    }

    [Test]
    public async Task Consumer_AutoOffsetResetLatest_OnlyGetsNewMessages()
    {
        // Arrange - produce messages before consumer starts
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce old messages
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"old-key-{i}",
                Value = $"old-value-{i}"
            }, CancellationToken.None);
        }

        // Act - create consumer with Latest offset reset
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Latest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Start consuming in background - should not get old messages
        var receivedMessages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var consumeTask = Task.Run(async () =>
        {
            try
            {
                await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
                {
                    receivedMessages.Add(msg);
                    if (receivedMessages.Count >= 1)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        });

        // Wait for consumer to get partition assignment before producing new message.
        // Assignment is published before position initialization, so also wait until
        // the latest reset position reaches the current high watermark.
        var assignmentTimeout = TimeSpan.FromSeconds(15);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (consumer.Assignment.Count == 0 && sw.Elapsed < assignmentTimeout)
        {
            await Task.Delay(100);
        }

        if (consumer.Assignment.Count == 0)
        {
            throw new InvalidOperationException("Consumer did not receive assignment within timeout");
        }

        TopicPartition[] assignedPartitions = consumer.Assignment.ToArray();
        var positionTimeout = TimeSpan.FromSeconds(15);
        sw.Restart();

        while (true)
        {
            TopicPartition? pendingPartition = null;
            long? pendingPosition = null;
            long pendingHigh = 0;

            foreach (TopicPartition partition in assignedPartitions)
            {
                long? position = consumer.GetPosition(partition);
                WatermarkOffsets watermarks = await consumer.QueryWatermarkOffsetsAsync(partition, cts.Token);
                if (position == watermarks.High)
                {
                    continue;
                }

                pendingPartition = partition;
                pendingPosition = position;
                pendingHigh = watermarks.High;
                break;
            }

            if (pendingPartition is null)
            {
                break;
            }

            if (sw.Elapsed >= positionTimeout)
            {
                throw new InvalidOperationException(
                    $"Consumer did not initialize latest position for {pendingPartition} within timeout (position={pendingPosition}, high={pendingHigh})");
            }

            await Task.Delay(100, cts.Token);
        }

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "new-key",
            Value = "new-value"
        }, CancellationToken.None);

        await consumeTask;

        // Assert - should only get the new message, not old ones
        await Assert.That(receivedMessages.Count).IsEqualTo(1);
        await Assert.That(receivedMessages[0].Key).IsEqualTo("new-key");
        await Assert.That(receivedMessages[0].Value).IsEqualTo("new-value");
    }

    [Test]
    public async Task Consumer_SeekAfterCommit_OverridesCommittedOffset()
    {
        // Tests that seek takes precedence over committed offset
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 5 messages
        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // First consumer: consume all and commit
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
            await foreach (ConsumeResult<string, string> msg in consumer1.ConsumeAsync(cts1.Token))
            {
                count++;
                if (count >= 5)
                {
                    break;
                }
            }

            // Commit at offset 5 (all messages consumed)
            await consumer1.CommitAsync();
        }

        // Second consumer: same group, but seek back to offset 1
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-2")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithSessionTimeout(TimeSpan.FromMilliseconds(10000))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer2.Assign(tp);

        // Seek to offset 1 (should override the committed offset of 5)
        consumer2.Seek(new TopicPartitionOffset(topic, 0, 1));

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer2.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts2.Token);

        // Assert - should get message at offset 1, not offset 5
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Offset).IsEqualTo(1);
        await Assert.That(r.Value).IsEqualTo("value-1");
    }

    [Test]
    public async Task Consumer_MultipleSeeks_LastSeekWins()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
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

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Act - multiple seeks, last one should win
        consumer.Seek(new TopicPartitionOffset(topic, 0, 2));
        consumer.Seek(new TopicPartitionOffset(topic, 0, 5));
        consumer.Seek(new TopicPartitionOffset(topic, 0, 7));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert - should get message at offset 7 (last seek)
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Offset).IsEqualTo(7);
        await Assert.That(r.Value).IsEqualTo("value-7");
    }

    [Test]
    public async Task Consumer_ParallelFetchFromMultiplePartitions_ConsumesAllMessages()
    {
        // This test verifies that parallel fetches work correctly across multiple partitions
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 6);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages to all 6 partitions
        const int MessagesPerPartition = 100;
        for (int partition = 0; partition < 6; partition++)
        {
            for (int i = 0; i < MessagesPerPartition; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-p{partition}-{i}",
                    Value = $"value-p{partition}-{i}",
                    Partition = partition
                }, CancellationToken.None);
            }
        }

        await producer.FlushWithTimeoutAsync();

        // Act - consume with prefetching enabled (default)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var receivedMessages = new List<ConsumeResult<string, string>>();
        var partitionCounts = new Dictionary<int, int>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            receivedMessages.Add(msg);
            partitionCounts[msg.Partition] = partitionCounts.GetValueOrDefault(msg.Partition) + 1;
            if (receivedMessages.Count >= 6 * MessagesPerPartition)
            {
                break;
            }
        }

        // Assert - should receive all messages from all partitions
        await Assert.That(receivedMessages.Count).IsEqualTo(6 * MessagesPerPartition);
        await Assert.That(partitionCounts.Count).IsEqualTo(6);
        foreach ((int partition, int count) in partitionCounts)
        {
            await Assert.That(count).IsEqualTo(MessagesPerPartition);
        }
    }

    [Test]
    public async Task Consumer_PrefetchEnabled_ImprovesThroughput()
    {
        // This test verifies that prefetching (enabled by default) works correctly
        // by consuming a large number of messages and checking timing
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithBatchSize(65536)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce a batch of messages
        const int TotalMessages = 1000;
        for (int i = 0; i < TotalMessages; i++)
        {
            await producer.FireAsync(topic, $"key-{i}", $"value-{i}");
        }

        await producer.FlushWithTimeoutAsync();

        // Act - consume with prefetching (default QueuedMinMessages = 100000)
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        int receivedCount = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            receivedCount++;
            if (receivedCount >= TotalMessages)
            {
                break;
            }
        }

        sw.Stop();

        // Assert - should receive all messages
        await Assert.That(receivedCount).IsEqualTo(TotalMessages);

        // With prefetching enabled, we should consume messages efficiently
        // This is more of a smoke test - if parallelization is broken, this would timeout
        await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task Consumer_OffsetOutOfRange_WithEarliest_ResetsToBeginning()
    {
        // This tests that when a consumer seeks to an invalid offset (beyond high watermark),
        // it recovers by resetting to earliest when AutoOffsetReset.Earliest is configured
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 3 messages (offsets 0, 1, 2)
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
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Seek to an offset that doesn't exist (way beyond high watermark)
        // This will cause OffsetOutOfRange error on fetch
        consumer.Seek(new TopicPartitionOffset(topic, 0, 999999));

        // With AutoOffsetReset.Earliest, should recover and get messages from beginning
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert - should reset to earliest and get first message
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(0);
        await Assert.That(result.Value.Value).IsEqualTo("value-0");
    }

    [Test]
    public async Task Consumer_StaleLeaderEpochOffsetOutOfRange_ConsumeAsyncResetsToBeginning()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-0",
            Value = "value-0"
        }, CancellationToken.None);
        await producer.FlushAsync(CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);
        consumer.Seek(new TopicPartitionOffset(topic, 0, 999999, leaderEpoch: int.MaxValue));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? recovered = null;

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            recovered = msg;
            break;
        }

        await Assert.That(recovered).IsNotNull();
        await Assert.That(recovered!.Value.Offset).IsEqualTo(0);
        await Assert.That(recovered.Value.Value).IsEqualTo("value-0");
    }

    [Test]
    public async Task Consumer_OffsetOutOfRange_WithLatest_ResetsToEnd()
    {
        // This tests that when AutoOffsetReset.Latest is configured and OffsetOutOfRange occurs,
        // the consumer resets to the end and only receives new messages
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 3 old messages
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"old-key-{i}",
                Value = $"old-value-{i}"
            }, CancellationToken.None);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Latest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Seek to an invalid offset to trigger OffsetOutOfRange
        consumer.Seek(new TopicPartitionOffset(topic, 0, 999999));

        // Start consuming in background
        var receivedMessages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var consumeTask = Task.Run(async () =>
        {
            try
            {
                await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
                {
                    receivedMessages.Add(msg);
                    if (receivedMessages.Count >= 1)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        });

        // Wait for consumer to recover from OffsetOutOfRange
        await Task.Delay(2000);

        // Produce a new message
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "new-key",
            Value = "new-value"
        }, CancellationToken.None);

        await consumeTask;

        // Assert - with Latest, should only get the new message
        await Assert.That(receivedMessages.Count).IsEqualTo(1);
        await Assert.That(receivedMessages[0].Key).IsEqualTo("new-key");
        await Assert.That(receivedMessages[0].Value).IsEqualTo("new-value");
    }

    [Test]
    public async Task Consumer_AutoOffsetResetByDuration_StartsFromMatchingTimestamp()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(keepOldRecords: true);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "old-key",
            Value = "old-value",
            Timestamp = DateTimeOffset.UtcNow.AddHours(-2)
        }, CancellationToken.None);
        await producer.FlushAsync(CancellationToken.None);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "recent-key",
            Value = "recent-value",
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1)
        }, CancellationToken.None);
        await producer.FlushAsync(CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetResetByDuration(TimeSpan.FromMinutes(30))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("recent-key");
        await Assert.That(result.Value.Value).IsEqualTo("recent-value");
    }

    [Test]
    public async Task Consumer_AutoOffsetResetByDuration_OlderThanLogStart_StartsFromBeginning()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(keepOldRecords: true);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "first-key",
            Value = "first-value",
            Timestamp = DateTimeOffset.UtcNow.AddHours(-2)
        }, CancellationToken.None);
        await producer.FlushAsync(CancellationToken.None);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "second-key",
            Value = "second-value",
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1)
        }, CancellationToken.None);
        await producer.FlushAsync(CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetResetByDuration(TimeSpan.FromDays(7))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("first-key");
        await Assert.That(result.Value.Value).IsEqualTo("first-value");
    }

    [Test]
    public async Task Consumer_AutoOffsetResetByDuration_AfterNewestMessage_StartsFromEnd()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "old-key",
            Value = "old-value",
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-10)
        }, CancellationToken.None);
        await producer.FlushAsync(CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetResetByDuration(TimeSpan.Zero)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ConsumeResult<string, string>?> consumeTask = consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token).AsTask();

        await Task.Delay(2000, cts.Token);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "new-key",
            Value = "new-value"
        }, CancellationToken.None);
        await producer.FlushAsync(CancellationToken.None);

        ConsumeResult<string, string>? result = await consumeTask;

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("new-key");
        await Assert.That(result.Value.Value).IsEqualTo("new-value");
    }

    [Test]
    public async Task Consumer_AutoOffsetResetNone_NoCommittedOffset_ThrowsException()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.None)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Assign(new TopicPartition(topic, 0));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
            {
                // Should throw before yielding
            }
        }).Throws<KafkaException>()
            .WithMessageContaining($"{topic}-0");
    }

    [Test]
    public async Task Consumer_OffsetOutOfRange_WithNone_ThrowsException()
    {
        // This tests that when AutoOffsetReset.None is configured and OffsetOutOfRange occurs,
        // the consumer throws a KafkaException
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce a message
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.None)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Seek to an invalid offset to trigger OffsetOutOfRange
        consumer.Seek(new TopicPartitionOffset(topic, 0, 999999));

        // With AutoOffsetReset.None, should throw KafkaException
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
            {
                // Should never get here
            }
        }).Throws<KafkaException>();
    }

    [Test]
    public async Task Consumer_OffsetOutOfRange_WithNone_FailsOnlyThatPartitionUntilItIsSoughtOrUnassigned()
    {
        // Offsets 0-9 of partition 0 are deleted, so offset 0 is out of range there; partition 1 is untouched.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        var failing = new TopicPartition(topic, 0);
        var healthy = new TopicPartition(topic, 1);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await ProduceAsync(failing, 20);
        await ProduceAsync(healthy, 20);

        await using (Admin.IAdminClient admin = Kafka.CreateAdminClient()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                         .Build())
        {
            await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [failing] = 10 });
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.None)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        int[] records = new int[2];

        // The failing partition's error names its fetch position; the healthy partition delivers all its records.
        consumer.Partitions.IncrementalAssign([new TopicPartitionOffset(topic, 0, 0), new TopicPartitionOffset(topic, 1, 0)]);
        List<KafkaException> errors = await ConsumeUntilAsync(static (r, e) => r[1] == 20 && e > 0);
        await Assert.That(errors[0].ErrorCode).IsEqualTo(Protocol.ErrorCode.OffsetOutOfRange);
        await Assert.That(errors[0].Message)
            .IsEqualTo($"Fetch position 0 is out of range for {topic}-0 and auto.offset.reset is 'none'");
        await Assert.That(records[0]).IsEqualTo(0);

        // Unassigned, the failing partition's error goes with it.
        consumer.Partitions.IncrementalUnassign([failing]);
        await ProduceAsync(healthy, 5);
        errors = await ConsumeUntilAsync(static (r, _) => r[1] == 25);
        await Assert.That(errors).IsEmpty();

        // Assigned again out of range, it fails again; a seek into range recovers it.
        consumer.Partitions.IncrementalAssign([new TopicPartitionOffset(topic, 0, 0)]);
        errors = await ConsumeUntilAsync(static (_, e) => e > 0);
        await Assert.That(errors[0].ErrorCode).IsEqualTo(Protocol.ErrorCode.OffsetOutOfRange);

        consumer.Positions.Seek(new TopicPartitionOffset(topic, 0, 10));
        errors = await ConsumeUntilAsync(static (r, _) => r[0] == 10);
        await Assert.That(errors).IsEmpty();
        await Assert.That(records).IsEquivalentTo([10, 25], EqualityComparer<int>.Default);

        async Task ProduceAsync(TopicPartition partition, int count)
        {
            for (int i = 0; i < count; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = partition.Topic,
                    Partition = partition.Partition,
                    Key = $"key-{i}",
                    Value = $"value-{i}"
                }, CancellationToken.None);
            }
        }

        // Each error ends one ConsumeAsync stream; the consumer itself goes on.
        async Task<List<KafkaException>> ConsumeUntilAsync(Func<int[], int, bool> done)
        {
            var seen = new List<KafkaException>();
            while (!done(records, seen.Count))
            {
                // A consumer that throws at once on every call would never observe the token.
                cts.Token.ThrowIfCancellationRequested();
                try
                {
                    await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
                    {
                        records[result.Partition]++;
                        if (done(records, seen.Count))
                        {
                            break;
                        }
                    }
                }
                catch (KafkaException ex) when (ex.ErrorCode == Protocol.ErrorCode.OffsetOutOfRange)
                {
                    seen.Add(ex);
                }
            }

            return seen;
        }
    }

    [Test]
    public async Task Consumer_ManualAssignMultiplePartitions_FetchesInParallel()
    {
        // This test verifies parallel fetching with manual partition assignment
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce messages to each partition
        const int MessagesPerPartition = 50;
        for (int partition = 0; partition < 4; partition++)
        {
            for (int i = 0; i < MessagesPerPartition; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-{partition}-{i}",
                    Value = $"partition-{partition}-msg-{i}",
                    Partition = partition
                }, CancellationToken.None);
            }
        }

        await producer.FlushWithTimeoutAsync();

        // Act - manually assign all 4 partitions
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Assign all partitions
        consumer.Assign(
            new TopicPartition(topic, 0),
            new TopicPartition(topic, 1),
            new TopicPartition(topic, 2),
            new TopicPartition(topic, 3));

        var receivedByPartition = new Dictionary<int, List<string>>();
        for (int i = 0; i < 4; i++)
        {
            receivedByPartition[i] = [];
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            receivedByPartition[msg.Partition].Add(msg.Value);
            int totalReceived = receivedByPartition.Values.Sum(l => l.Count);
            if (totalReceived >= 4 * MessagesPerPartition)
            {
                break;
            }
        }

        // Assert - should have received all messages from all partitions
        for (int partition = 0; partition < 4; partition++)
        {
            await Assert.That(receivedByPartition[partition].Count).IsEqualTo(MessagesPerPartition);
        }
    }
}
