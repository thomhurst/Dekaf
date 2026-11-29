using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// Tests for concurrent access patterns commonly seen in production applications.
/// Validates thread-safety of producers and consumers under realistic contention.
/// </summary>
[Category("Resilience")]
public sealed class ConcurrentAccessPatternTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task SharedProducer_MultipleTasks_AllMessagesDelivered()
    {
        // Common pattern: single producer shared across multiple async tasks
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int TaskCount = 10;
        const int MessagesPerTask = 20;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var allResults = new ConcurrentBag<RecordMetadata>();
        var errors = new ConcurrentBag<Exception>();

        Task[] tasks = Enumerable.Range(0, TaskCount).Select(taskId => Task.Run(async () =>
        {
            for (int i = 0; i < MessagesPerTask; i++)
            {
                try
                {
                    RecordMetadata result = await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"task-{taskId}",
                        Value = $"task-{taskId}-msg-{i}"
                    }, CancellationToken.None);
                    allResults.Add(result);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        await Assert.That(errors).IsEmpty();
        await Assert.That(allResults).Count().IsEqualTo(TaskCount * MessagesPerTask);
    }

    [Test]
    public async Task SharedProducer_MixedFireAndForgetAndAwait_AllDelivered()
    {
        // Real-world: some code paths await, others fire-and-forget
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        const int FireAndForgetCount = 20;
        const int AwaitedCount = 20;

        // Fire-and-forget from one task
        var ffTask = Task.Run(async () =>
        {
            for (int i = 0; i < FireAndForgetCount; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"ff-{i}",
                    Value = $"fire-and-forget-{i}"
                }, CancellationToken.None);
            }
        });

        // Awaited from another task
        var awaitedResults = new ConcurrentBag<RecordMetadata>();
        var awaitTask = Task.Run(async () =>
        {
            for (int i = 0; i < AwaitedCount; i++)
            {
                RecordMetadata result = await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"awaited-{i}",
                    Value = $"awaited-value-{i}"
                }, CancellationToken.None);
                awaitedResults.Add(result);
            }
        });

        await Task.WhenAll(ffTask, awaitTask);
        await producer.FlushWithTimeoutAsync();

        await Assert.That(awaitedResults).Count().IsEqualTo(AwaitedCount);

        // Verify all messages arrived
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"mixed-verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        int totalExpected = FireAndForgetCount + AwaitedCount;
        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= totalExpected)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(totalExpected);
    }

    [Test]
    public async Task MultipleTopicProducers_SharedBaseProducer_IndependentTopics()
    {
        // Pattern: one base producer, multiple topic-specific producers for different services
        string ordersTopic = await KafkaContainer.CreateTestTopicAsync();
        string eventsTopic = await KafkaContainer.CreateTestTopicAsync();
        string metricsTopic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> baseProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        ITopicProducer<string, string> ordersProducer = baseProducer.ForTopic(ordersTopic);
        ITopicProducer<string, string> eventsProducer = baseProducer.ForTopic(eventsTopic);
        ITopicProducer<string, string> metricsProducer = baseProducer.ForTopic(metricsTopic);

        // Concurrent production to different topics
        Task[] tasks = new[]
        {
            Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    await ordersProducer.ProduceAsync($"order-{i}", $"order-data-{i}");
                }
            }),
            Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    await eventsProducer.ProduceAsync($"event-{i}", $"event-data-{i}");
                }
            }),
            Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    await metricsProducer.ProduceAsync($"metric-{i}", $"metric-data-{i}");
                }
            })
        };

        await Task.WhenAll(tasks);

        // Verify each topic got 10 messages
        await VerifyTopicMessageCount(ordersTopic, 10);
        await VerifyTopicMessageCount(eventsTopic, 10);
        await VerifyTopicMessageCount(metricsTopic, 10);
    }

    [Test]
    public async Task MultipleProducers_SameTopic_NoResponseCrossContamination()
    {
        // Multiple independent producers writing to the same topic
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int ProducerCount = 3;
        const int MessagesPerProducer = 30;

        var producers = new List<IKafkaProducer<string, string>>();
        for (int i = 0; i < ProducerCount; i++)
        {
            producers.Add(await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId($"concurrent-producer-{i}")
                .BuildAsync());
        }

        try
        {
            var results = new ConcurrentDictionary<int, List<RecordMetadata>>();

            Task[] tasks = Enumerable.Range(0, ProducerCount).Select(producerId => Task.Run(async () =>
            {
                var producerResults = new List<RecordMetadata>();
                for (int i = 0; i < MessagesPerProducer; i++)
                {
                    RecordMetadata result = await producers[producerId].ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"producer-{producerId}-key-{i}",
                        Value = $"producer-{producerId}-value-{i}"
                    }, CancellationToken.None);
                    producerResults.Add(result);
                }

                results[producerId] = producerResults;
            })).ToArray();

            await Task.WhenAll(tasks);

            // All results should reference the same topic
            int totalMessages = results.Values.Sum(r => r.Count);
            await Assert.That(totalMessages).IsEqualTo(ProducerCount * MessagesPerProducer);

            foreach ((_, List<RecordMetadata> producerResults) in results)
            {
                foreach (RecordMetadata result in producerResults)
                {
                    await Assert.That(result.Topic).IsEqualTo(topic);
                }
            }
        }
        finally
        {
            foreach (IKafkaProducer<string, string> producer in producers)
            {
                await producer.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task ProducerAndConsumer_ConcurrentOperation_NoInterference()
    {
        // Produce and consume happening simultaneously on the same topic
        string topic = await KafkaContainer.CreateTestTopicAsync();
        const int MessageCount = 50;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"concurrent-op-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var consumed = new ConcurrentBag<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // Start consumer in background
        var consumeTask = Task.Run(async () =>
        {
            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                consumed.Add(msg);
                if (consumed.Count >= MessageCount)
                {
                    break;
                }
            }
        });

        // Small delay to let consumer join group
        await Task.Delay(2000);

        // Produce concurrently
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"concurrent-{i}",
                Value = $"concurrent-value-{i}"
            }, CancellationToken.None);
        }

        await consumeTask;

        await Assert.That(consumed).Count().IsEqualTo(MessageCount);
    }

    [Test]
    public async Task CallbackBasedProduction_ConcurrentCallbacks_ThreadSafe()
    {
        // Verify callbacks work correctly under concurrent load
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        const int MessageCount = 100;
        var delivered = new ConcurrentBag<RecordMetadata>();
        var deliveryErrors = new ConcurrentBag<Exception>();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Send all messages with callbacks
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.FireAsync(
                new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"callback-{i}",
                    Value = $"callback-value-{i}"
                },
                (metadata, error) =>
                {
                    if (error is not null)
                    {
                        deliveryErrors.Add(error);
                    }
                    else
                    {
                        delivered.Add(metadata);
                    }
                });
        }

        await producer.FlushWithTimeoutAsync();

        await Assert.That(deliveryErrors).IsEmpty();
        await Assert.That(delivered).Count().IsEqualTo(MessageCount);

        // Verify all have correct topic
        foreach (RecordMetadata meta in delivered)
        {
            await Assert.That(meta.Topic).IsEqualTo(topic);
        }
    }

    [Test]
    public async Task MultipleConsumersSameGroup_SharedPartitions_AllMessagesConsumed()
    {
        // Two consumers in the same group share partitions
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        string groupId = $"shared-group-{Guid.NewGuid():N}";
        const int MessageCount = 40;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce to all partitions
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        var allConsumed = new ConcurrentBag<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // Two consumers in same group
        var consumer1Task = Task.Run(async () =>
        {
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(groupId)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            consumer.Subscribe(topic);

            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                allConsumed.Add(msg);
                if (allConsumed.Count >= MessageCount)
                {
                    break;
                }
            }
        });

        var consumer2Task = Task.Run(async () =>
        {
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(groupId)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            consumer.Subscribe(topic);

            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                allConsumed.Add(msg);
                if (allConsumed.Count >= MessageCount)
                {
                    break;
                }
            }
        });

        // Wait for consumers to signal completion or timeout.
        try
        {
            await Task.WhenAll(consumer1Task, consumer2Task).WaitAsync(TimeSpan.FromSeconds(45));
        }
        catch (TimeoutException)
        {
            // The count assertion below gives the test-specific failure.
        }

        cts.Cancel();

        // Both consumers together should have consumed all messages
        // (some may be duplicated during rebalance, but at least messageCount should exist)
        await Assert.That(allConsumed.Count).IsGreaterThanOrEqualTo(MessageCount);

        // Verify no duplicates by offset+partition
        int uniqueMessages = allConsumed
            .Select(m => (m.Partition, m.Offset))
            .Distinct()
            .Count();

        await Assert.That(uniqueMessages).IsEqualTo(MessageCount);
    }

    private async Task VerifyTopicMessageCount(string topic, int expectedCount)
    {
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= expectedCount)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(expectedCount);
    }
}
