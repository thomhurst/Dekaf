using System.Collections.Concurrent;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for concurrent admin operations.
/// Verifies that concurrent admin client operations do not cause race conditions
/// or inconsistent state.
/// Closes #222
/// </summary>
[Category("Admin")]
public class ConcurrentAdminTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private IAdminClient CreateAdminClient()
    {
        return new AdminClientBuilder()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-admin-client")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
    }

    #region Concurrent CreateTopics

    [Test]
    public async Task ConcurrentCreateTopicsAsync_DifferentTopics_AllSucceed()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();
        const int Concurrency = 5;
        var topicNames = Enumerable.Range(0, Concurrency)
            .Select(_ => $"concurrent-create-{Guid.NewGuid():N}")
            .ToList();

        // Act - create all topics concurrently
        var tasks = topicNames.Select(name =>
            admin.CreateTopicsAsync([
                new NewTopic { Name = name, NumPartitions = 2, ReplicationFactor = 1 }
            ]).AsTask()
        ).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Allow metadata to propagate
        await Task.Delay(3000).ConfigureAwait(false);

        // Assert - all topics should be describable
        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync(topicNames).ConfigureAwait(false);

        await Assert.That(descriptions.Count).IsEqualTo(Concurrency);
        foreach (string topicName in topicNames)
        {
            await Assert.That(descriptions).ContainsKey(topicName);
            await Assert.That(descriptions[topicName].Partitions.Count).IsEqualTo(2);
        }

        // Cleanup
        await admin.DeleteTopicsAsync(topicNames).ConfigureAwait(false);
    }

    #endregion

    #region Concurrent DescribeTopics

    [Test]
    public async Task ConcurrentDescribeTopicsAsync_DifferentTopics_AllReturnCorrectResults()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();
        const int Concurrency = 5;
        var topicNames = new List<string>();

        for (int i = 0; i < Concurrency; i++)
        {
            int partitions = i + 1; // each topic has a different partition count
            string topic = await KafkaContainer.CreateTestTopicAsync(partitions).ConfigureAwait(false);
            topicNames.Add(topic);
        }

        // Act - describe all topics concurrently, each in its own call
        var results = new ConcurrentDictionary<string, TopicDescription>();
        var tasks = topicNames.Select(name =>
            Task.Run(async () =>
            {
                IReadOnlyDictionary<string, TopicDescription> desc = await admin.DescribeTopicsAsync([name]).ConfigureAwait(false);
                if (desc.TryGetValue(name, out TopicDescription? topicDesc))
                {
                    results[name] = topicDesc;
                }
            })
        ).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Assert - all topics should have correct partition counts
        await Assert.That(results.Count).IsEqualTo(Concurrency);
        for (int i = 0; i < Concurrency; i++)
        {
            int expectedPartitions = i + 1;
            string topicName = topicNames[i];
            await Assert.That(results).ContainsKey(topicName);
            await Assert.That(results[topicName].Partitions.Count).IsEqualTo(expectedPartitions);
        }
    }

    #endregion

    #region Concurrent AlterConfigs

    [Test]
    public async Task ConcurrentAlterConfigsAsync_DifferentTopics_AllSucceed()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();
        const int Concurrency = 5;
        var topicNames = new List<string>();

        for (int i = 0; i < Concurrency; i++)
        {
            string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
            topicNames.Add(topic);
        }

        // Act - alter configs concurrently with different retention values
        var retentionValues = Enumerable.Range(0, Concurrency)
            .Select(i => ((i + 1) * 3600000).ToString()) // 1h, 2h, 3h, 4h, 5h
            .ToList();

        var tasks = topicNames.Select((name, index) =>
        {
            var configs = new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>
            {
                [ConfigResource.Topic(name)] =
                [
                    new ConfigEntry { Name = "retention.ms", Value = retentionValues[index] }
                ]
            };
            return admin.AlterConfigsAsync(configs).AsTask();
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Assert - each topic should have its specific retention value
        for (int i = 0; i < Concurrency; i++)
        {
            string topicName = topicNames[i];
            string expectedRetention = retentionValues[i];

            string? updatedValue = await WaitForConditionAsync(
                async () =>
                {
                    IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync([ConfigResource.Topic(topicName)])
                        .ConfigureAwait(false);
                    return configs[ConfigResource.Topic(topicName)]
                        .First(c => c.Name == "retention.ms").Value;
                },
                value => value == expectedRetention).ConfigureAwait(false);

            await Assert.That(updatedValue).IsEqualTo(expectedRetention);
        }
    }

    #endregion

    #region Concurrent CreatePartitions and DescribeTopics

    [Test]
    public async Task ConcurrentCreatePartitionsAndDescribeTopics_ConsistentView()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1).ConfigureAwait(false);

        // Act - simultaneously increase partitions and describe the topic
        Task createPartitionsTask = admin.CreatePartitionsAsync(
            new Dictionary<string, int> { [topic] = 4 }).AsTask();

        Task<IReadOnlyDictionary<string, TopicDescription>> describeTask = admin.DescribeTopicsAsync([topic]).AsTask();

        await Task.WhenAll(createPartitionsTask, describeTask).ConfigureAwait(false);

        // The describe may have caught the state before or after partition creation.
        // Either way, no exception should have been thrown.
        IReadOnlyDictionary<string, TopicDescription> describeResult = describeTask.Result;
        await Assert.That(describeResult).ContainsKey(topic);

        int partitionCount = describeResult[topic].Partitions.Count;
        // Partition count should be either 1 (before) or 4 (after)
        await Assert.That(partitionCount is 1 or 4).IsTrue();

        // Wait for partition creation to fully propagate, then verify final state.
        TopicDescription finalDescription = await WaitForConditionAsync(
            async () =>
            {
                IReadOnlyDictionary<string, TopicDescription> desc = await admin.DescribeTopicsAsync([topic]).ConfigureAwait(false);
                return desc[topic];
            },
            desc => desc.Partitions.Count == 4,
            maxRetries: 10,
            initialDelayMs: 1000).ConfigureAwait(false);

        await Assert.That(finalDescription.Partitions.Count).IsEqualTo(4);
    }

    #endregion

    #region Concurrent ListConsumerGroupOffsets

    [Test]
    public async Task ConcurrentListConsumerGroupOffsetsAsync_DifferentGroups_AllSucceed()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();
        const int Concurrency = 3;

        // Create topics and produce/consume so groups actually exist with committed offsets.
        // This avoids CoordinatorNotAvailable errors that occur with brand-new groups
        // that have never been seen by the broker.
        var groupIds = new List<string>();
        var topicNames = new List<string>();

        for (int i = 0; i < Concurrency; i++)
        {
            string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
            topicNames.Add(topic);
            string groupId = $"test-group-{Guid.NewGuid():N}";
            groupIds.Add(groupId);

            // Produce a message to the topic
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId($"test-producer-{i}")
                .BuildAsync();

            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = "value"
            }, CancellationToken.None).ConfigureAwait(false);

            // Consume and commit so the group coordinator is established
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId(groupId)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            consumer.Subscribe(topic);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConsumeResult<string, string>? msg = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), cts.Token)
                .ConfigureAwait(false);
        }

        // Allow group coordinator state to stabilize
        await Task.Delay(3000).ConfigureAwait(false);

        // Act - query offsets for all groups concurrently with retry for transient errors
        var results = new ConcurrentDictionary<string, IReadOnlyDictionary<TopicPartition, long>>();
        var exceptions = new ConcurrentBag<Exception>();

        var tasks = groupIds.Select(groupId =>
            Task.Run(async () =>
            {
                try
                {
                    // Retry with backoff for transient CoordinatorNotAvailable errors
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        try
                        {
                            IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(groupId)
                                .ConfigureAwait(false);
                            results[groupId] = offsets;
                            return;
                        }
                        catch (Errors.GroupException) when (attempt < 4)
                        {
                            await Task.Delay(1000 * (attempt + 1)).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            })
        ).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Assert - all calls should have completed without errors
        await Assert.That(exceptions).IsEmpty();
        await Assert.That(results.Count).IsEqualTo(Concurrency);

        // Each group should have offsets committed
        foreach (string groupId in groupIds)
        {
            await Assert.That(results).ContainsKey(groupId);
        }
    }

    #endregion

    #region Admin Operations During Active Production/Consumption

    [Test]
    public async Task AdminOperationsDuringActiveProduction_NoInterference()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2).ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-concurrent")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - produce messages while simultaneously performing admin operations
        const int MessageCount = 20;
        var produceExceptions = new ConcurrentBag<Exception>();
        var adminExceptions = new ConcurrentBag<Exception>();
        int producedCount = 0;

        var produceTask = Task.Run(async () =>
        {
            for (int i = 0; i < MessageCount; i++)
            {
                try
                {
                    await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"key-{i}",
                        Value = $"value-{i}"
                    }, CancellationToken.None).ConfigureAwait(false);

                    Interlocked.Increment(ref producedCount);
                }
                catch (Exception ex)
                {
                    produceExceptions.Add(ex);
                }
            }
        });

        // Run admin operations concurrently with production
        var adminTask = Task.Run(async () =>
        {
            try
            {
                // Describe the topic while producing
                IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic]).ConfigureAwait(false);
                await Assert.That(descriptions).ContainsKey(topic);

                // Describe cluster while producing
                ClusterDescription cluster = await admin.DescribeClusterAsync().ConfigureAwait(false);
                await Assert.That(cluster.Nodes.Count).IsGreaterThan(0);

                // Describe configs while producing
                IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync([ConfigResource.Topic(topic)])
                    .ConfigureAwait(false);
                await Assert.That(configs).ContainsKey(ConfigResource.Topic(topic));
            }
            catch (Exception ex)
            {
                adminExceptions.Add(ex);
            }
        });

        await Task.WhenAll(produceTask, adminTask).ConfigureAwait(false);

        // Assert - neither production nor admin operations should have failed
        await Assert.That(produceExceptions).IsEmpty();
        await Assert.That(adminExceptions).IsEmpty();
        await Assert.That(producedCount).IsEqualTo(MessageCount);
    }

    [Test]
    public async Task AdminOperationsDuringActiveConsumption_NoInterference()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        // Pre-produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-pre")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        const int MessageCount = 5;
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        await using IAdminClient admin = CreateAdminClient();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Act - consume messages while simultaneously performing admin operations
        var consumeExceptions = new ConcurrentBag<Exception>();
        var adminExceptions = new ConcurrentBag<Exception>();
        var consumedMessages = new ConcurrentBag<string>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var consumeTask = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < MessageCount; i++)
                {
                    ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), cts.Token)
                        .ConfigureAwait(false);
                    if (result is { } r)
                    {
                        consumedMessages.Add(r.Value);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected if timeout reached
            }
            catch (Exception ex)
            {
                consumeExceptions.Add(ex);
            }
        });

        var adminTask = Task.Run(async () =>
        {
            try
            {
                // Small delay to let consumer start subscribing
                await Task.Delay(1000).ConfigureAwait(false);

                // Describe topic while consuming
                IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic]).ConfigureAwait(false);
                await Assert.That(descriptions).ContainsKey(topic);

                // Describe cluster while consuming
                ClusterDescription cluster = await admin.DescribeClusterAsync().ConfigureAwait(false);
                await Assert.That(cluster.Nodes.Count).IsGreaterThan(0);

                // List topics while consuming
                IReadOnlyList<TopicListing> topics = await admin.ListTopicsAsync().ConfigureAwait(false);
                await Assert.That(topics.Count).IsGreaterThan(0);
            }
            catch (Exception ex)
            {
                adminExceptions.Add(ex);
            }
        });

        await Task.WhenAll(consumeTask, adminTask).ConfigureAwait(false);

        // Assert
        await Assert.That(adminExceptions).IsEmpty();
        await Assert.That(consumeExceptions).IsEmpty();
        await Assert.That(consumedMessages.Count).IsGreaterThan(0);
    }

    #endregion

    #region Multiple Admin Clients Concurrently

    [Test]
    public async Task MultipleAdminClients_ConcurrentDescribeCluster_AllSucceed()
    {
        // Arrange & Act - create multiple admin clients and use them concurrently
        const int Concurrency = 5;
        var results = new ConcurrentBag<ClusterDescription>();
        var exceptions = new ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, Concurrency).Select(_ =>
            Task.Run(async () =>
            {
                await using IAdminClient admin = CreateAdminClient();
                try
                {
                    ClusterDescription cluster = await admin.DescribeClusterAsync().ConfigureAwait(false);
                    results.Add(cluster);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            })
        ).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Assert
        await Assert.That(exceptions).IsEmpty();
        await Assert.That(results.Count).IsEqualTo(Concurrency);

        // All clients should report the same cluster info
        var controllerIds = results.Select(r => r.ControllerId).Distinct().ToList();
        await Assert.That(controllerIds.Count).IsEqualTo(1);
    }

    #endregion

    #region Concurrent Mixed Operations

    [Test]
    public async Task ConcurrentMixedAdminOperations_NoRaceConditions()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();

        // Create topics upfront for operations that need them
        string topic1 = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string topic2 = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string topic3 = await KafkaContainer.CreateTestTopicAsync(partitions: 2).ConfigureAwait(false);

        var exceptions = new ConcurrentBag<Exception>();

        // Act - run multiple different admin operations concurrently
        var describeTopicsTask = Task.Run(async () =>
        {
            try
            {
                IReadOnlyDictionary<string, TopicDescription> desc = await admin.DescribeTopicsAsync([topic1, topic2, topic3])
                    .ConfigureAwait(false);
                await Assert.That(desc.Count).IsEqualTo(3);
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        var describeClusterTask = Task.Run(async () =>
        {
            try
            {
                ClusterDescription cluster = await admin.DescribeClusterAsync().ConfigureAwait(false);
                await Assert.That(cluster.Nodes.Count).IsGreaterThan(0);
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        var describeConfigsTask = Task.Run(async () =>
        {
            try
            {
                IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync([ConfigResource.Topic(topic1)])
                    .ConfigureAwait(false);
                await Assert.That(configs.Count).IsGreaterThan(0);
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        var listTopicsTask = Task.Run(async () =>
        {
            try
            {
                IReadOnlyList<TopicListing> topics = await admin.ListTopicsAsync().ConfigureAwait(false);
                await Assert.That(topics.Count).IsGreaterThan(0);
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        var listGroupsTask = Task.Run(async () =>
        {
            try
            {
                IReadOnlyList<GroupListing> groups = await admin.ListConsumerGroupsAsync().ConfigureAwait(false);
                await Assert.That(groups).IsNotNull();
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        await Task.WhenAll(
            describeTopicsTask,
            describeClusterTask,
            describeConfigsTask,
            listTopicsTask,
            listGroupsTask
        ).ConfigureAwait(false);

        // Assert
        await Assert.That(exceptions).IsEmpty();
    }

    #endregion
}
