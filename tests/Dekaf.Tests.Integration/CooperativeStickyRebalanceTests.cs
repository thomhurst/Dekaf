using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Producer;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for KIP-848 incremental group rebalancing and manual incremental assign/unassign.
/// </summary>
[Category("ConsumerGroup")]
public sealed class CooperativeStickyRebalanceTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task IncrementalAssign_AddPartitions_AllPartitionsAssigned()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Initially assign 2 partitions
        consumer.Assign(
            new TopicPartition(topic, 0),
            new TopicPartition(topic, 1));

        // Incrementally assign 2 more
        consumer.IncrementalAssign([
            new TopicPartitionOffset(topic, 2, 0),
            new TopicPartitionOffset(topic, 3, 0)
        ]);

        // Produce to all 4 partitions
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int p = 0; p < 4; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-p{p}",
                Value = $"value-p{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Consume from all 4 partitions
        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= 4)
            {
                break;
            }
        }

        await Assert.That(messages).Count().IsEqualTo(4);

        var partitions = messages.Select(m => m.Partition).Distinct().OrderBy(p => p).ToList();
        await Assert.That(partitions).Count().IsEqualTo(4);
    }

    [Test]
    [Arguments(1)]
    [Arguments(100)]
    [Timeout(60_000)]
    public async Task IncrementalAssign_ExplicitOffsetReplaysBufferedRecords(
        int queuedMinMessages, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken))
        {
            await producer.ProduceAsync(topic, "key", "first", cancellationToken);
            await producer.ProduceAsync(topic, "key", "second", cancellationToken);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithQueuedMinMessages(queuedMinMessages)
            .WithMaxPollRecords(1)
            .WithPartitionEof(true)
            .BuildAsync(cancellationToken);
        TopicPartitionOffset start = new(topic, 0, 0);
        consumer.Partitions.IncrementalAssign([start]);

        List<long> delivered = [];

        await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync(cancellationToken))
        {
            if (batch.IsPartitionEof)
            {
                break;
            }

            foreach (ConsumeRawRecord record in batch)
            {
                delivered.Add(record.Offset);
            }

            if (delivered.Count == 1)
            {
                consumer.Partitions.IncrementalAssign([start]);
            }
        }

        await Assert.That(delivered).IsEquivalentTo([0L, 0L, 1L], EqualityComparer<long>.Default, CollectionOrdering.Matching);
    }

    [Test]
    public async Task IncrementalUnassign_RemovePartitions_RemainingPartitionsStillActive()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        // Assign all 4 partitions
        consumer.Assign(
            new TopicPartition(topic, 0),
            new TopicPartition(topic, 1),
            new TopicPartition(topic, 2),
            new TopicPartition(topic, 3));

        // Unassign partitions 2 and 3
        consumer.IncrementalUnassign([
            new TopicPartition(topic, 2),
            new TopicPartition(topic, 3)
        ]);

        // Produce to partitions 0 and 1 only
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int p = 0; p < 2; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-p{p}",
                Value = $"value-p{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // Should receive messages from remaining partitions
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

        await Assert.That(messages).Count().IsEqualTo(2);

        var partitions = messages.Select(m => m.Partition).Distinct().OrderBy(p => p).ToList();
        await Assert.That(partitions).Count().IsEqualTo(2);
        await Assert.That(partitions[0]).IsEqualTo(0);
        await Assert.That(partitions[1]).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Unassign_WhileGroupSubscribed_ThrowsAndKeepsCoordinatorAssignment(bool incremental)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        var listener = new TestRebalanceListener();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-before",
            Value = "value-before",
            Partition = 0
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"incremental-unassign-subscribed-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithRebalanceListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Consuming the first record proves the member joined and received its assignment.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(first).IsNotNull();
        await Assert.That(() => consumer.Assignment.Count)
            .Eventually(x => x.IsEqualTo(2), TimeSpan.FromSeconds(30));

        await Assert.That(() =>
            {
                if (incremental)
                {
                    consumer.Partitions.IncrementalUnassign([new TopicPartition(topic, 1)]);
                }
                else
                {
                    consumer.Partitions.Unassign();
                }
            })
            .Throws<InvalidOperationException>();
        await Assert.That(consumer.Subscription).Contains(topic);
        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
        await Assert.That(consumer.Assignment).Contains(new TopicPartition(topic, 1));

        // The rejected call leaves partition 1 consumed by this member.
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key-after",
            Value = "value-after",
            Partition = 1
        }, CancellationToken.None);

        ConsumeResult<string, string>? second = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Value.Partition).IsEqualTo(1);
        await Assert.That(listener.RevokedCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task CooperativeRebalance_TwoConsumers_PartitionsRedistributed()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        string groupId = $"coop-rebalance-{Guid.NewGuid():N}";
        var listener1 = new TestRebalanceListener();
        var listener2 = new TestRebalanceListener();

        // Produce messages to all partitions
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int p = 0; p < 4; p++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{p}",
                Value = $"value-{p}",
                Partition = p
            }, CancellationToken.None);
        }

        // First consumer joins
        // The KIP-848 group coordinator assigns partitions incrementally on the server
        await using IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithRebalanceListener(listener1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer1.Subscribe(topic);

        // Start consumer1 consuming in background so it can drive cooperative rebalance rounds
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var consumer1Task = Task.Run(async () =>
        {
            try
            {
                await foreach (ConsumeResult<string, string> _ in consumer1.ConsumeAsync(cts1.Token))
                {
                    // Keep consuming to drive rebalance state machine
                }
            }
            catch (OperationCanceledException) { }
        });

        // Wait for initial assignment
        await Assert.That(() => listener1.AssignedCallCount)
            .Eventually(x => x.IsGreaterThanOrEqualTo(1), TimeSpan.FromSeconds(30));

        // Second consumer joins the same group
        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithRebalanceListener(listener2)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        // Start consumer2 consuming in background to trigger group join
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var consumer2Task = Task.Run(async () =>
        {
            try
            {
                await foreach (ConsumeResult<string, string> _ in consumer2.ConsumeAsync(cts2.Token))
                {
                    // Keep consuming to drive rebalance state machine
                }
            }
            catch (OperationCanceledException) { }
        });

        // Wait for cooperative rebalance to complete (2 rounds)
        await Assert.That(() => listener1.RevokedCallCount)
            .Eventually(x => x.IsGreaterThanOrEqualTo(1), TimeSpan.FromSeconds(30));

        await Assert.That(() => listener2.AssignedCallCount)
            .Eventually(x => x.IsGreaterThanOrEqualTo(1), TimeSpan.FromSeconds(30));

        await Assert.That(listener1.AssignedCallCount).IsGreaterThanOrEqualTo(1);

        // Clean up background tasks
        await cts1.CancelAsync();
        await cts2.CancelAsync();
        try
        {
            await Task.WhenAll(consumer1Task, consumer2Task);
        }
        catch (OperationCanceledException) { }
    }

    [Test]
    public async Task CooperativeRebalance_WithPrefetch_DoesNotEmitRevokedPartitionRecordsAfterAssignmentChanges()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        string groupId = $"prefetch-revoke-{Guid.NewGuid():N}";
        var afterRebalanceMessages = new ConcurrentQueue<ConsumeResult<string, string>>();
        int collectAfterRebalance = 0;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int partition = 0; partition < 4; partition++)
        {
            for (int i = 0; i < 80; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-{partition}-{i}",
                    Value = $"value-{partition}-{i}",
                    Partition = partition
                }, CancellationToken.None);
            }
        }

        await using IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(16)
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer1.Subscribe(topic);

        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var consumer1Task = Task.Run(async () =>
        {
            try
            {
                await foreach (ConsumeResult<string, string> message in consumer1.ConsumeAsync(cts1.Token))
                {
                    if (Volatile.Read(ref collectAfterRebalance) != 0)
                    {
                        afterRebalanceMessages.Enqueue(message);
                    }

                    await Task.Delay(10, cts1.Token);
                }
            }
            catch (OperationCanceledException) { }
        });

        await Assert.That(() => consumer1.Assignment.ToArray().Count(tp => tp.Topic == topic))
            .Eventually(x => x.IsEqualTo(4), TimeSpan.FromSeconds(30));

        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(16)
            .WithFetchMaxWait(TimeSpan.FromMilliseconds(100))
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer2.Subscribe(topic);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var consumer2Task = Task.Run(async () =>
        {
            try
            {
                await foreach (ConsumeResult<string, string> _ in consumer2.ConsumeAsync(cts2.Token))
                {
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            await Assert.That(() => consumer1.Assignment.ToArray().Count(tp => tp.Topic == topic))
                .Eventually(x => x.IsEqualTo(2), TimeSpan.FromSeconds(45));
            await Assert.That(() => consumer2.Assignment.ToArray().Count(tp => tp.Topic == topic))
                .Eventually(x => x.IsEqualTo(2), TimeSpan.FromSeconds(45));

            var retainedPartitions = consumer1.Assignment
                .Where(tp => tp.Topic == topic)
                .Select(tp => tp.Partition)
                .ToHashSet();
            var revokedPartitions = Enumerable.Range(0, 4)
                .Where(partition => !retainedPartitions.Contains(partition))
                .ToHashSet();

            Volatile.Write(ref collectAfterRebalance, 1);

            foreach (int partition in retainedPartitions)
            {
                for (int i = 0; i < 10; i++)
                {
                    await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Key = $"post-key-{partition}-{i}",
                        Value = $"post-value-{partition}-{i}",
                        Partition = partition
                    }, CancellationToken.None);
                }
            }

            await Assert.That(() => afterRebalanceMessages.Count)
                .Eventually(x => x.IsGreaterThanOrEqualTo(10), TimeSpan.FromSeconds(30));

            var revokedAfterRebalance = afterRebalanceMessages
                .Where(message => revokedPartitions.Contains(message.Partition))
                .ToList();

            await Assert.That(revokedAfterRebalance).IsEmpty();
        }
        finally
        {
            await cts1.CancelAsync();
            await cts2.CancelAsync();
            try
            {
                await Task.WhenAll(consumer1Task, consumer2Task);
            }
            catch (OperationCanceledException) { }
        }
    }

    [Test]
    public async Task OnPartitionsLost_ShortSessionTimeout_CallbackFires()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"partitions-lost-{Guid.NewGuid():N}";
        var listener = new TestRebalanceListener();

        // Produce a message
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
            .WithSessionTimeout(TimeSpan.FromMilliseconds(6000))
            .WithRebalanceListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Consume to trigger assignment
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(listener.AssignedCallCount).IsGreaterThanOrEqualTo(1);
    }

    private sealed class TestRebalanceListener : IRebalanceListener
    {
        private int _assignedCount;
        private int _revokedCount;
        private int _lostCount;

        public int AssignedCallCount => _assignedCount;
        public int RevokedCallCount => _revokedCount;
        public int LostCallCount => _lostCount;

        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _assignedCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _revokedCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lostCount);
            return ValueTask.CompletedTask;
        }
    }
}
