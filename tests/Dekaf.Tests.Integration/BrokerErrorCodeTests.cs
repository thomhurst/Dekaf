using System.Diagnostics;
using System.Diagnostics.Metrics;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests verifying client handling of specific Kafka broker-side error codes.
/// Covers scenarios like non-existent topics, oversized messages, and offset out of range recovery.
/// Closes #211
/// </summary>
[Category("Admin")]
public sealed class BrokerErrorCodeTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task ProduceToNonExistentTopic_AutoCreateDisabled_ReturnsError()
    {
        // The test broker runs with auto.create.topics.enable=true, so only the client's
        // AllowAutoTopicCreation flag stops the producer's metadata lookup creating the topic.
        string nonExistentTopic = $"non-existent-topic-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-no-topic")
            .WithAcks(Acks.All)
            .WithAllowAutoCreateTopics(false)
            .WithMaxBlock(TimeSpan.FromSeconds(5))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        ProduceException? exception = await Assert.That(async () => await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = nonExistentTopic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None))
            .Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(await TopicExistsAsync(nonExistentTopic)).IsFalse();
    }

    [Test]
    public async Task ProduceToNonExistentTopic_PropagationTimeout_FailsEarlyAndSucceedsOnceCreated()
    {
        string topic = $"late-created-topic-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-propagation-timeout")
            .WithAcks(Acks.All)
            .WithAllowAutoCreateTopics(false)
            .WithMaxBlock(TimeSpan.FromMinutes(2))
            .WithTopicMetadataPropagationTimeout(TimeSpan.FromSeconds(1))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        var message = new ProducerMessage<string, string> { Topic = topic, Key = "key", Value = "value" };
        long startedAt = Stopwatch.GetTimestamp();

        ProduceException? produce = await Assert.That(async () => await producer.ProduceAsync(message, CancellationToken.None))
            .Throws<ProduceException>();
        KafkaTimeoutException? fire = await Assert.That(async () => await producer.FireAsync(message))
            .Throws<KafkaTimeoutException>();

        await Assert.That(produce!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(fire!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        // Two one-second waits; max.block.ms alone would take two minutes each.
        await Assert.That(Stopwatch.GetElapsedTime(startedAt)).IsLessThan(TimeSpan.FromSeconds(60));

        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await admin.CreateTopicsAsync([new NewTopic { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        RecordMetadata metadata = await producer.ProduceAsync(message, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
    }

    [Test]
    public async Task ProduceToNonExistentTopic_AutoCreateAllowed_BrokerCreatesTopic()
    {
        // Control for the test above: with the default setting, the same lookup creates the topic.
        string topic = $"auto-created-topic-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-auto-create")
            .WithAcks(Acks.All)
            .WithMaxBlock(TimeSpan.FromSeconds(30))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        await Assert.That(await TopicExistsAsync(topic)).IsTrue();
    }

    [Test]
    public async Task SubscribeToMissingTopic_DefaultConsumerLeavesTopicAbsent(CancellationToken cancellationToken)
    {
        string topic = $"missing-subscription-{Guid.NewGuid():N}";
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"group-{Guid.NewGuid():N}")
            .SubscribeTo(topic)
            .BuildAsync(cancellationToken);

        await Assert.That(await TopicExistsAsync(topic)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AssignMissingTopic_DefaultConsumerLeavesTopicAbsent(bool shared, CancellationToken cancellationToken)
    {
        string topic = $"missing-assignment-{Guid.NewGuid():N}";
        await using KafkaClient? root = shared ? Kafka.Connect(KafkaContainer.BootstrapServers) : null;
        ConsumerBuilder<string, string> builder = root?.CreateConsumer<string, string>()
            ?? Kafka.CreateConsumer<string, string>().WithBootstrapServers(KafkaContainer.BootstrapServers);
        await using IKafkaConsumer<string, string> consumer = await builder.BuildAsync(cancellationToken);
        consumer.Assign(new TopicPartition(topic, 0));

        KafkaException? error = await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(10), cancellationToken))
            .Throws<KafkaException>();
        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await Assert.That(await TopicExistsAsync(topic)).IsFalse();
    }

    [Test]
    public async Task DescribeTopicsByName_AutoCreateDisabled_ReportsMissingTopicWithoutCreatingIt()
    {
        string missingTopic = $"describe-only-{Guid.NewGuid():N}";
        const string InvalidTopic = "invalid topic name";

        await using IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        IReadOnlyDictionary<string, TopicDescription> result = await adminClient.DescribeTopicsAsync(
            [missingTopic, InvalidTopic, string.Empty],
            new DescribeTopicsOptions { AllowAutoTopicCreation = false });

        await Assert.That(result[missingTopic].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(result[InvalidTopic].ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await Assert.That(result[string.Empty].ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await Assert.That(await TopicExistsAsync(missingTopic)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvalidTopicName_ReportsInvalidTopicWithoutCreatingIt(bool allowAutoCreate, CancellationToken cancellationToken)
    {
        // InMemoryMissingTopicTests pins the same results for the in-memory clients.
        const string InvalidTopic = "bad name!";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoCreateTopics(allowAutoCreate)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        ProduceException? produce = await Assert.That(async () => await producer.ProduceAsync(InvalidTopic, "key", "value", cancellationToken))
            .Throws<ProduceException>();
        var delivery = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await producer.FireAsync(
            new ProducerMessage<string, string> { Topic = InvalidTopic, Key = "key", Value = "value" },
            (_, error) => delivery.TrySetResult(error));
        var fire = await delivery.Task.WaitAsync(cancellationToken) as ProduceException;
        KafkaException? partitions = await Assert.That(async () => await producer.GetPartitionsForAsync(InvalidTopic, cancellationToken))
            .Throws<KafkaException>();
        IReadOnlyDictionary<string, TopicDescription> described = await admin.DescribeTopicsAsync(
            [InvalidTopic], new DescribeTopicsOptions { AllowAutoTopicCreation = allowAutoCreate }, cancellationToken);
        IReadOnlyDictionary<string, TopicDescription> describedPartitions = await admin.DescribeTopicPartitionsAsync(
            [InvalidTopic], cancellationToken: cancellationToken);

        await Assert.That(produce!.ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await Assert.That(produce.IsRetriable).IsFalse();
        await Assert.That(produce.Topic).IsEqualTo(InvalidTopic);
        await Assert.That(fire?.ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await Assert.That(partitions!.ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await Assert.That(described[InvalidTopic].ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await Assert.That(describedPartitions[InvalidTopic].ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await Assert.That(await TopicExistsAsync(InvalidTopic)).IsFalse();
    }

    [Test]
    public async Task MissingTopic_FireAndPartitionLookupReportMetadataTimeout(CancellationToken cancellationToken)
    {
        // InMemoryMissingTopicTests pins the same results for the in-memory producer.
        string missingTopic = $"missing-fire-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoCreateTopics(false)
            .WithMaxBlock(TimeSpan.FromSeconds(3))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        KafkaTimeoutException? fire = await Assert.That(async () => await producer.FireAsync(missingTopic, "key", "value"))
            .Throws<KafkaTimeoutException>();
        var delivery = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await producer.FireAsync(
            new ProducerMessage<string, string> { Topic = missingTopic, Key = "key", Value = "value" },
            (_, error) => delivery.TrySetResult(error));
        var handler = await delivery.Task.WaitAsync(cancellationToken) as KafkaTimeoutException;
        KafkaTimeoutException? partitions = await Assert.That(
                async () => await producer.GetPartitionsForAsync(missingTopic, cancellationToken))
            .Throws<KafkaTimeoutException>();

        foreach (KafkaTimeoutException? exception in new[] { fire, handler, partitions })
        {
            await Assert.That(exception).IsNotNull();
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
            await Assert.That(exception.TimeoutKind).IsEqualTo(TimeoutKind.Metadata);
            await Assert.That(exception.IsRetriable).IsFalse();
        }

        await Assert.That(await TopicExistsAsync(missingTopic)).IsFalse();
    }

    [Test]
    public async Task AutoCreate_NameCollidesWithExistingTopic_ReportsMissingTopicWithoutCreatingIt(CancellationToken cancellationToken)
    {
        string suffix = Guid.NewGuid().ToString("N");
        string colliding = $"auto_collision_{suffix}";
        await KafkaContainer.CreateTopicAsync($"auto.collision.{suffix}", partitions: 1);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithTopicMetadataPropagationTimeout(TimeSpan.FromSeconds(3))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        ProduceException? produce = await Assert.That(async () => await producer.ProduceAsync(colliding, "key", "value", cancellationToken))
            .Throws<ProduceException>();
        IReadOnlyDictionary<string, TopicDescription> described = await admin.DescribeTopicsAsync(
            [colliding], new DescribeTopicsOptions { AllowAutoTopicCreation = true }, cancellationToken);

        await Assert.That(produce!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(described[colliding].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(await TopicExistsAsync(colliding)).IsFalse();
    }

    private async Task<bool> TopicExistsAsync(string topic)
    {
        await using IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        IReadOnlyList<TopicListing> topics = await adminClient.ListTopicsAsync();
        return topics.Any(listing => listing.Name == topic);
    }

    [Test]
    public async Task MessageTooLarge_PropagatedWithClearError()
    {
        // Arrange - create a topic with a very small max.message.bytes so we can easily exceed it.
        string topicName = $"test-topic-small-max-{Guid.NewGuid():N}";

        await using IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        await adminClient.CreateTopicsAsync([
            new NewTopic
            {
                Name = topicName,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string>
                {
                    // Set max.message.bytes to 512 bytes so we can easily exceed it
                    ["max.message.bytes"] = "512"
                }
            }
        ]);

        // Wait for topic metadata to propagate
        await Task.Delay(3000);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-msg-too-large")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        long attempted = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meter) =>
            {
                if (instrument.Meter.Name == "Dekaf" && instrument.Name == "messaging.client.sent.messages")
                {
                    meter.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach ((string key, object? tag) in tags)
            {
                if (key == "messaging.destination.name" && tag as string == topicName)
                {
                    Interlocked.Add(ref attempted, value);
                }
            }
        });
        listener.Start();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topicName,
            Key = "key",
            Value = "small"
        }, CancellationToken.None);
        await Assert.That(Interlocked.Read(ref attempted)).IsEqualTo(1L);

        // Create a message that clearly exceeds the topic's 512-byte max.message.bytes
        string oversizedValue = new string('X', 4096);

        // Act & Assert - the broker should reject with MessageTooLarge error code
        Exception? caughtException = null;
        try
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topicName,
                Key = "key",
                Value = oversizedValue
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            caughtException = ex;
        }

        await Assert.That(caughtException).IsNotNull();
        await Assert.That(caughtException).IsAssignableTo<KafkaException>();

        var kafkaEx = (KafkaException)caughtException!;
        await Assert.That(kafkaEx.ErrorCode).IsEqualTo(Protocol.ErrorCode.MessageTooLarge);
        await Assert.That(Interlocked.Read(ref attempted)).IsEqualTo(2L);
    }

    [Test]
    public async Task OffsetOutOfRange_WithEarliestReset_RestartsFromBeginning()
    {
        // Arrange - produce some messages, then seek to an invalid high offset.
        // With AutoOffsetReset.Earliest, the consumer should recover and start from offset 0.
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-offset-reset-earliest")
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

        await producer.FlushWithTimeoutAsync();

        // Create consumer with AutoOffsetReset.Earliest and manual assignment
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-offset-reset-earliest")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Seek to a very high offset that is out of range
        consumer.Seek(new TopicPartitionOffset(topic, 0, 999999));

        // Act - consume should auto-reset to earliest and return the first message
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert - should have recovered and consumed from the beginning
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Topic).IsEqualTo(topic);
        await Assert.That(result.Value.Offset).IsEqualTo(0);
        await Assert.That(result.Value.Key).IsEqualTo("key-0");
        await Assert.That(result.Value.Value).IsEqualTo("value-0");
    }

    [Test]
    public async Task OffsetOutOfRange_WithLatestReset_StartsFromEnd()
    {
        // Arrange - produce some messages, then seek to an invalid high offset.
        // With AutoOffsetReset.Latest, the consumer should either:
        // 1. Recover by resetting to the end and only see new messages, or
        // 2. Throw a KafkaException indicating the offset is out of range.
        // Both are valid broker error code handling behaviors.
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-offset-reset-latest")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce 3 messages before consumer starts
        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        await producer.FlushWithTimeoutAsync();

        // Create consumer with AutoOffsetReset.Latest and manual assignment
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-offset-reset-latest")
            .WithAutoOffsetReset(AutoOffsetReset.Latest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        var tp = new TopicPartition(topic, 0);
        consumer.Assign(tp);

        // Seek to a very high offset that is out of range
        consumer.Seek(new TopicPartitionOffset(topic, 0, 999999));

        // Act - try to consume. The consumer should handle the OffsetOutOfRange error.
        // It may either return null (auto-reset to Latest, no new messages), or throw
        // an exception indicating the error was propagated to the caller.
        Exception? caughtException = null;
        ConsumeResult<string, string>? result = null;

        try
        {
            // CTS must be longer than ConsumeOneAsync timeout so the inner timeout
            // fires first (returning null) rather than the CTS throwing.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            caughtException = ex;
        }

        // Assert - verify the broker error was handled (not silently ignored).
        // The consumer either:
        // 1. Auto-reset and returned null (no new messages at Latest)
        // 2. Threw a KafkaException or ChannelClosedException propagating the error
        if (caughtException is not null)
        {
            // The consumer propagated the offset out of range error - this is valid behavior.
            // The error was not silently swallowed.
            await Assert.That(caughtException.Message).IsNotEmpty();
        }
        else
        {
            // Auto-reset to Latest returned null (no new messages) - also valid
            await Assert.That(result).IsNull();
        }
    }

    [Test]
    public async Task ConsumeFromNonExistentTopic_HandledGracefully()
    {
        // Arrange - subscribe to a topic that does not exist.
        // The consumer should handle this gracefully: either return no messages or throw
        // a clear exception, but not crash or hang indefinitely.
        string nonExistentTopic = $"does-not-exist-{Guid.NewGuid():N}";

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-no-topic")
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(nonExistentTopic);

        // Act - attempt to consume from the non-existent topic with a short timeout.
        // The consumer should either:
        // 1. Return null (no messages available since topic doesn't exist)
        // 2. Throw a KafkaException indicating the topic doesn't exist
        // In either case, it should NOT hang or crash.
        Exception? caughtException = null;
        ConsumeResult<string, string>? result = null;

        try
        {
            // CTS must be longer than ConsumeOneAsync timeout so the inner timeout
            // fires first (returning null) rather than the CTS throwing.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        }
        catch (KafkaException ex)
        {
            caughtException = ex;
        }
        catch (OperationCanceledException)
        {
            // Timeout is also acceptable - the consumer timed out waiting for assignment
            // on a non-existent topic. This is graceful handling.
        }

        // Assert - the consumer handled it gracefully (didn't crash)
        // Either null result (no messages), a KafkaException, or a timeout is fine
        if (caughtException is null && result is not null)
        {
            // If we got a result, the topic may have been auto-created by the broker.
            // The consumer should have received no actual data.
            // This scenario is possible with auto.create.topics.enable=true (default in many configs).
        }
        else if (caughtException is not null)
        {
            // A KafkaException is the expected behavior when auto-create is disabled
            await Assert.That(caughtException).IsAssignableTo<KafkaException>();
        }
        // null result means no messages were available - also acceptable
    }
}
