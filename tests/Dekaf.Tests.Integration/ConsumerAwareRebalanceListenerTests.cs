using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
public sealed class ConsumerAwareRebalanceListenerTests(KafkaTestContainer kafka)
    : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task RevokedCallback_CanCommitOwnedOffsets()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4);
        string groupId = $"consumer-aware-revoke-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        for (int partition = 0; partition < 4; partition++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition,
                Key = $"key-{partition}",
                Value = $"value-{partition}"
            });
        }

        var listener = new CommittingRebalanceListener();
        await using IKafkaConsumer<string, string> consumer1 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithRebalanceListener(listener)
            .BuildAsync();
        consumer1.Subscribe(topic);
        List<ConsumeResult<string, string>> consumed = await ConsumeMessagesAsync(consumer1, count: 4);
        await Assert.That(consumed).Count().IsEqualTo(4);

        await using IKafkaConsumer<string, string> consumer2 = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync();
        consumer2.Subscribe(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ConsumeResult<string, string>?> consumer2Task = consumer2.ConsumeOneAsync(
            TimeSpan.FromSeconds(30),
            timeout.Token).AsTask();

        // Give the callback's commit the full deadline, even if the revocation arrives late in a read.
        await SyncUntilAsync((KafkaConsumer<string, string>)consumer1, listener.Committed.Task, timeout.Token);
        TopicPartitionOffset[] committed = await listener.Committed.Task;

        await Assert.That(committed).IsNotEmpty();
        foreach (TopicPartitionOffset offset in committed)
        {
            long? actual = await consumer1.Positions.GetCommittedOffsetAsync(
                new TopicPartition(offset.Topic, offset.Partition),
                timeout.Token);
            await Assert.That(actual).IsEqualTo(offset.Offset);
        }

        await timeout.CancelAsync();
        try
        {
            await consumer2Task;
        }
        catch (OperationCanceledException) { }
    }

    [Test]
    public async Task AssignedCallback_CanSeekPauseResumeAndQueryOffsets()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"consumer-aware-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "first",
            Value = "first"
        });
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "second",
            Value = "second"
        });

        var listener = new SeekingRebalanceListener();
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithRebalanceListener(listener)
            .BuildAsync();
        consumer.Subscribe(topic);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("second");
        await Assert.That(listener.AssignmentContainedCallbackPartitions).IsTrue();
        await Assert.That(listener.PauseResumeObserved).IsTrue();
        await Assert.That(listener.WatermarksQueried).IsTrue();
        IRebalanceConsumer? retained = listener.RetainedView;
        await Assert.That(retained).IsNotNull();
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => _ = retained!.Assignment);
        await Assert.That(exception.Message).Contains("callback has completed");
    }

    [Test]
    public async Task AssignedCallback_SeekToBeginningAfterDeleteRecords_StartsAtLogStartOffset()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var partition = new TopicPartition(topic, 0);
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .WithAcks(Acks.All)
                         .BuildAsync())
        {
            for (int i = 0; i < 5; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-{i}",
                    Value = $"value-{i}"
                });
            }
        }

        await using (Admin.IAdminClient admin = Kafka.CreateAdminClient()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                         .Build())
        {
            IReadOnlyDictionary<TopicPartition, long> deleted = await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long>
            {
                [partition] = 2
            });
            await Assert.That(deleted[partition]).IsEqualTo(2);
        }

        // AutoOffsetReset.Latest: a seek to offset 0 (below the log start offset) would be reset to
        // the end of the partition and skip the retained records.
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"consumer-aware-seek-beginning-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Latest)
            .WithRebalanceListener(new SeekToBeginningRebalanceListener())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Subscribe(topic);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Offset).IsEqualTo(2);
        await Assert.That(result.Value.Value).IsEqualTo("value-2");
    }

    private sealed class SeekToBeginningRebalanceListener : IConsumerAwareRebalanceListener
    {
        public ValueTask OnPartitionsAssignedAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            consumer.SeekToBeginning(partitions.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsRevokedAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SeekingRebalanceListener : IConsumerAwareRebalanceListener
    {
        public IRebalanceConsumer? RetainedView
        {
            get; private set;
        }
        public bool AssignmentContainedCallbackPartitions
        {
            get; private set;
        }
        public bool PauseResumeObserved
        {
            get; private set;
        }
        public bool WatermarksQueried
        {
            get; private set;
        }

        public async ValueTask OnPartitionsAssignedAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            TopicPartition[] assigned = partitions.ToArray();
            RetainedView = consumer;
            AssignmentContainedCallbackPartitions = assigned.All(consumer.Assignment.Contains);
            consumer.Pause(assigned);
            PauseResumeObserved = assigned.All(consumer.Paused.Contains);
            consumer.Resume(assigned);
            WatermarkOffsets watermarks = await consumer.QueryWatermarkOffsetsAsync(
                assigned[0],
                cancellationToken).ConfigureAwait(false);
            WatermarksQueried = watermarks.High >= 2;
            consumer.Seek(new TopicPartitionOffset(
                assigned[0].Topic,
                assigned[0].Partition,
                1));
        }

        public ValueTask OnPartitionsRevokedAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CommittingRebalanceListener : IConsumerAwareRebalanceListener
    {
        public TaskCompletionSource<TopicPartitionOffset[]> Committed
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnPartitionsAssignedAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnPartitionsRevokedAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            TopicPartitionOffset[] offsets = partitions
                .Select(static partition => new TopicPartitionOffset(
                    partition.Topic,
                    partition.Partition,
                    1))
                .ToArray();
            if (offsets.Length == 0)
            {
                return;
            }

            try
            {
                await consumer.CommitAsync(offsets, cancellationToken).ConfigureAwait(false);
                Committed.TrySetResult(offsets);
            }
            catch (Exception exception)
            {
                Committed.TrySetException(exception);
                throw;
            }
        }

        public ValueTask OnPartitionsLostAsync(
            IRebalanceConsumer consumer,
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }
}
