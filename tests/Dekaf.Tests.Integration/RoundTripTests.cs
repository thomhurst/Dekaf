using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

/// <summary>
/// End-to-end round-trip tests validating produce and consume scenarios.
/// </summary>
[Category("Serialization")]
public class RoundTripTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task RoundTrip_SimpleMessage_PreservesData()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act
        RecordMetadata producedMetadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "round-trip-key",
            Value = "round-trip-value"
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(consumed).IsNotNull();
        ConsumeResult<string, string> c = consumed!.Value;
        await Assert.That(c.Topic).IsEqualTo(topic);
        await Assert.That(c.Key).IsEqualTo("round-trip-key");
        await Assert.That(c.Value).IsEqualTo("round-trip-value");
        await Assert.That(c.Partition).IsEqualTo(producedMetadata.Partition);
        await Assert.That(c.Offset).IsEqualTo(producedMetadata.Offset);
    }

    [Test]
    public async Task RoundTrip_MessageWithHeaders_PreservesHeaders()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        var headers = new Headers
        {
            { "correlationId", "abc123"u8.ToArray() },
            { "source", "test"u8.ToArray() },
            { "timestamp", "2024-01-01T00:00:00Z"u8.ToArray() }
        };

        // Act
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = headers
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(consumed).IsNotNull();
        ConsumeResult<string, string> c = consumed!.Value;
        await Assert.That(c.Headers.Count).IsGreaterThanOrEqualTo(3);

        Header correlationId = c.Headers.FirstOrDefault(h => h.Key == "correlationId");
        await Assert.That(correlationId.Key).IsNotNull();
        await Assert.That(System.Text.Encoding.UTF8.GetString(correlationId.Value.Span)).IsEqualTo("abc123");
    }

    [Test]
    public async Task RoundTrip_NullKey_Handled()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = null,
            Value = "value-with-null-key"
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(consumed).IsNotNull();
        ConsumeResult<string, string> c = consumed!.Value;
        await Assert.That(c.Key).IsNull();
        await Assert.That(c.Value).IsEqualTo("value-with-null-key");
    }

    [Test]
    public async Task RoundTrip_EmptyValue_Handled()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = string.Empty
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(consumed).IsNotNull();
        ConsumeResult<string, string> c = consumed!.Value;
        await Assert.That(c.Key).IsEqualTo("key");
        await Assert.That(c.Value).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task RoundTrip_LargeMessage_PreservesData()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        string largeValue = new string('A', 50_000); // 50KB

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "large-key",
            Value = largeValue
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(consumed).IsNotNull();
        ConsumeResult<string, string> c = consumed!.Value;
        await Assert.That(c.Value).IsEqualTo(largeValue);
        await Assert.That(c.Value.Length).IsEqualTo(50_000);
    }

    [Test]
    public async Task RoundTrip_MultipleMessages_PreservesOrder()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        const int MessageCount = 20;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act - produce messages in order
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i:D3}",
                Value = $"value-{i:D3}"
            }, CancellationToken.None);
        }

        // Consume all messages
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

        // Assert - order should be preserved within partition
        await Assert.That(consumed).Count().IsEqualTo(MessageCount);
        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(consumed[i].Offset).IsEqualTo(i);
            await Assert.That(consumed[i].Value).IsEqualTo($"value-{i:D3}");
        }
    }

    [Test]
    public async Task RoundTrip_UnicodeContent_PreservesData()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        string unicodeKey = "键-Ключ-キー-مفتاح";
        string unicodeValue = "值-Значение-値-قيمة-🎉🚀💡";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = unicodeKey,
            Value = unicodeValue
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(consumed).IsNotNull();
        ConsumeResult<string, string> c = consumed!.Value;
        await Assert.That(c.Key).IsEqualTo(unicodeKey);
        await Assert.That(c.Value).IsEqualTo(unicodeValue);
    }

    [Test]
    public async Task RoundTrip_SpecificPartition_WorksCorrectly()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act - produce to specific partition
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value-partition-2",
            Partition = 2
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(consumed).IsNotNull();
        ConsumeResult<string, string> c = consumed!.Value;
        await Assert.That(c.Partition).IsEqualTo(2);
        await Assert.That(c.Value).IsEqualTo("value-partition-2");
        await Assert.That(metadata.Partition).IsEqualTo(2);
    }

    [Test]
    public async Task RoundTrip_Timestamp_IsPreserved()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Timestamp = timestamp
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert - timestamp should be close (within 1 second due to millisecond precision)
        await Assert.That(consumed).IsNotNull();
        double diff = Math.Abs((consumed!.Value.Timestamp - timestamp).TotalMilliseconds);
        await Assert.That(diff).IsLessThan(1000);
    }

    [Test]
    public async Task RoundTrip_LogAppendTimeTopic_RecordCarriesBrokerAppendTime()
    {
        string topic = $"log-append-time-{Guid.NewGuid():N}";
        await using (Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build())
        {
            await adminClient.CreateTopicsAsync([
                new Dekaf.Admin.NewTopic
                {
                    Name = topic,
                    NumPartitions = 1,
                    ReplicationFactor = 1,
                    Configs = new Dictionary<string, string> { ["message.timestamp.type"] = "LogAppendTime" }
                }
            ]);
        }

        await KafkaContainer.WaitForTopicReadyAsync(topic);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        DateTimeOffset beforeProduce = DateTimeOffset.UtcNow.AddMinutes(-5);
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1000)
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // The broker replaces the producer's CreateTime with its append time.
        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.TimestampType).IsEqualTo(TimestampType.LogAppendTime);
        await Assert.That(consumed.Value.Timestamp).IsGreaterThan(beforeProduce);
        await Assert.That(metadata.Timestamp).IsEqualTo(consumed.Value.Timestamp);
    }

    [Test]
    public async Task RoundTrip_CreateTimeTopic_MetadataCarriesStoredTimestamps()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(keepOldRecords: true);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Different timestamps in one call, out of order, and a record without its own timestamp.
        var start = DateTimeOffset.FromUnixTimeMilliseconds(
            DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        DateTimeOffset?[] timestamps = [start, start.AddMinutes(5), start.AddMinutes(-5), null];

        ProducerMessage<string, string> CreateMessage(DateTimeOffset? timestamp)
        {
            return new()
            {
                Topic = topic,
                Key = "key",
                Value = "value",
                Timestamp = timestamp
            };
        }

        var produced = new List<RecordMetadata>
        {
            await producer.ProduceAsync(CreateMessage(start.AddMinutes(1)), CancellationToken.None)
        };
        produced.AddRange(await producer.ProduceAllAsync(timestamps.Select(CreateMessage), CancellationToken.None));

        var delivered = new TaskCompletionSource<RecordMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        await producer.FireAsync(CreateMessage(start.AddMinutes(2)), (metadata, exception) =>
        {
            if (exception is null)
            {
                delivered.TrySetResult(metadata);
            }
            else
            {
                delivered.TrySetException(exception);
            }
        });
        produced.Add(await delivered.Task.WaitAsync(TimeSpan.FromSeconds(30)));

        var stored = new Dictionary<long, DateTimeOffset>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (stored.Count < produced.Count)
        {
            ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
            await Assert.That(consumed).IsNotNull();
            stored.Add(consumed!.Value.Offset, consumed.Value.Timestamp);
        }

        foreach (RecordMetadata metadata in produced)
        {
            await Assert.That(metadata.Timestamp).IsEqualTo(stored[metadata.Offset]);
        }

        await Assert.That(produced[0].Timestamp).IsEqualTo(start.AddMinutes(1));
    }

    [Test]
    public async Task RoundTrip_TimestampTypeChanged_ExistingRecordKeepsTimestampAndType()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(keepOldRecords: true);
        var createTime = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        var message = new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Timestamp = createTime
        };

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.ProduceAsync(message, CancellationToken.None);

        await using (Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build())
        {
            await adminClient.IncrementalAlterConfigsAsync(
                new Dictionary<Admin.ConfigResource, IReadOnlyList<Admin.ConfigAlter>>
                {
                    [Admin.ConfigResource.Topic(topic)] = [Admin.ConfigAlter.Set("message.timestamp.type", "LogAppendTime")]
                });
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        var partition = new TopicPartition(topic, 0);
        consumer.Assign(partition);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // The broker applies the new setting asynchronously, so produce until a record shows it.
        ConsumeResult<string, string>? consumed;
        do
        {
            await producer.ProduceAsync(message, cts.Token);
            consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
            await Assert.That(consumed).IsNotNull();
        }
        while (consumed!.Value.TimestampType != TimestampType.LogAppendTime);

        await Assert.That(consumed.Value.Offset).IsGreaterThan(0);
        await Assert.That(consumed.Value.Timestamp).IsGreaterThan(createTime.AddMinutes(30));

        // Fetch the first record again, now that the setting applies.
        consumer.Seek(new TopicPartitionOffset(topic, 0, 0));
        ConsumeResult<string, string>? existing = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(existing!.Value.Offset).IsEqualTo(0);
        await Assert.That(existing.Value.TimestampType).IsEqualTo(TimestampType.CreateTime);
        await Assert.That(existing.Value.Timestamp).IsEqualTo(createTime);
    }

    [Test]
    public async Task RoundTrip_ConcurrentProducers_AllMessagesConsumed()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        const int ProducerCount = 3;
        const int MessagesPerProducer = 5;

        var producers = new List<IKafkaProducer<string, string>>();
        for (int i = 0; i < ProducerCount; i++)
        {
            producers.Add(await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId($"test-producer-{i}")
                .BuildAsync());
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Act - produce from all producers concurrently
        var produceTasks = new List<Task>();
        for (int p = 0; p < ProducerCount; p++)
        {
            int producerId = p;
            produceTasks.Add(Task.Run(async () =>
            {
                for (int m = 0; m < MessagesPerProducer; m++)
                {
                    await producers[producerId].ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"producer-{producerId}-msg-{m}",
                        Value = $"value-{producerId}-{m}"
                    }, CancellationToken.None);
                }
            }));
        }

        await Task.WhenAll(produceTasks);

        // Consume all messages
        var consumed = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            consumed.Add(msg);
            if (consumed.Count >= ProducerCount * MessagesPerProducer)
            {
                break;
            }
        }

        // Cleanup producers
        foreach (IKafkaProducer<string, string> producer in producers)
        {
            await producer.DisposeAsync();
        }

        // Assert
        await Assert.That(consumed).Count().IsEqualTo(ProducerCount * MessagesPerProducer);
    }

    [Test]
    public async Task RoundTrip_ByteSerializer_WorksCorrectly()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        byte[] keyBytes = new byte[] { 1, 2, 3, 4, 5 };
        byte[] valueBytes = new byte[] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 };

        await using IKafkaProducer<byte[], byte[]> producer = await Kafka.CreateProducer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<byte[], byte[]> consumer = await Kafka.CreateConsumer<byte[], byte[]>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        // Act
        await producer.ProduceAsync(new ProducerMessage<byte[], byte[]>
        {
            Topic = topic,
            Key = keyBytes,
            Value = valueBytes
        }, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<byte[], byte[]>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(consumed).IsNotNull();
        ConsumeResult<byte[], byte[]> c = consumed!.Value;
        await Assert.That(c.Key).IsEquivalentTo(keyBytes, EqualityComparer<byte>.Default);
        await Assert.That(c.Value).IsEquivalentTo(valueBytes, EqualityComparer<byte>.Default);
    }
}
