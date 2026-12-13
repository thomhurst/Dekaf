using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

[Category("Consumer")]
public sealed class BufferedBatchDeliveryTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(120_000)]
    public async Task HandlerFailure_CloseCommitsOnlySuccessfulBatches_AndRestartsFailedBatch(
        bool completeFirstBatch, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        string group = $"buffered-batch-{Guid.NewGuid():N}";
        int perPartition = completeFirstBatch ? 4 : 2;
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken))
        {
            for (int partition = 0; partition < 2; partition++)
            {
                for (int i = 0; i < perPartition; i++)
                {
                    await producer.ProduceAsync(new ProducerMessage<string, string>
                    {
                        Topic = topic,
                        Partition = partition,
                        Key = "key",
                        Value = $"{partition}-{i}"
                    }, cancellationToken);
                }
            }
        }

        var proven = new Dictionary<TopicPartition, long>();
        var failed = new HashSet<(int Partition, long Offset)>();
        await using (IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(group, cancellationToken))
        {
            consumer.Subscribe(topic);
            int batchIndex = 0;
            await Assert.That(async () =>
            {
                await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync(cancellationToken).Batch(4, cancellationToken))
                {
                    if (completeFirstBatch && batchIndex++ == 0)
                    {
                        foreach (ConsumeResult<string, string> record in batch)
                        {
                            proven[new TopicPartition(topic, record.Partition)] = record.Offset + 1;
                        }

                        continue;
                    }

                    foreach (ConsumeResult<string, string> record in batch)
                    {
                        failed.Add((record.Partition, record.Offset));
                    }

                    throw new InvalidOperationException("batch handler failed");
                }
            }).Throws<InvalidOperationException>();
            await consumer.CloseAsync(cancellationToken);
        }

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync(group, cancellationToken);
        for (int partition = 0; partition < 2; partition++)
        {
            var key = new TopicPartition(topic, partition);
            if (proven.TryGetValue(key, out long offset))
            {
                await Assert.That(committed[key]).IsEqualTo(offset);
            }
            else
            {
                await Assert.That(committed.ContainsKey(key)).IsFalse();
            }
        }

        var replayed = new HashSet<(int Partition, long Offset)>();
        await using IKafkaConsumer<string, string> restart = await CreateConsumerAsync(group, cancellationToken);
        restart.Subscribe(topic);
        await foreach (ConsumeResult<string, string> record in restart.ConsumeAsync(cancellationToken).Take(4, cancellationToken))
        {
            replayed.Add((record.Partition, record.Offset));
        }

        await Assert.That(replayed).IsEquivalentTo(failed, EqualityComparer<(int Partition, long Offset)>.Default);
    }

    [Test]
    [Arguments(1)]
    [Arguments(1000)]
    [Timeout(120_000)]
    public async Task CancelledFill_CommitAsyncCommitsOnlyReturnedBatch(
        int queuedMinMessages, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"buffered-batch-cancel-{Guid.NewGuid():N}";
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken))
        {
            for (int i = 0; i < 6; i++)
            {
                await producer.ProduceAsync(topic, "key", $"value-{i}", cancellationToken);
            }
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var deserializer = new CancelOnValue("value-5", stop);
        await using (IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .WithGroupId(group)
                         .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                         .WithQueuedMinMessages(queuedMinMessages)
                         .WithValueDeserializer(deserializer)
                         .BuildAsync(cancellationToken))
        {
            consumer.Subscribe(topic);
            var returned = new List<long>();
            await Assert.That(async () =>
            {
                await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync(stop.Token).Batch(4, stop.Token))
                {
                    returned.AddRange(batch.Select(record => record.Offset));
                }
            }).Throws<OperationCanceledException>();
            await Assert.That(returned).IsEquivalentTo([0L, 1L, 2L, 3L], EqualityComparer<long>.Default);

            await consumer.CommitAsync(cancellationToken);
            await Assert.That(await consumer.GetCommittedOffsetAsync(new TopicPartition(topic, 0), cancellationToken))
                .IsEqualTo(4L);

            // The same consumer returns the unreturned records again.
            await foreach (IReadOnlyList<ConsumeResult<string, string>> batch in consumer.ConsumeAsync(cancellationToken).Batch(2, cancellationToken))
            {
                await Assert.That(batch[0].Offset).IsEqualTo(4L);
                await Assert.That(batch[1].Offset).IsEqualTo(5L);
                break;
            }
        }

        // The batch was not committed, so a restarted consumer gets it too.
        await using IKafkaConsumer<string, string> restart = await CreateConsumerAsync(group, cancellationToken);
        restart.Subscribe(topic);
        await foreach (ConsumeResult<string, string> record in restart.ConsumeAsync(cancellationToken))
        {
            await Assert.That(record.Offset).IsEqualTo(4L);
            break;
        }
    }

    private sealed class CancelOnValue(string value, CancellationTokenSource cancellation) : IDeserializer<string>
    {
        private bool _cancelled;

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            string result = Serializers.String.Deserialize(data, context);
            if (!_cancelled && result == value)
            {
                _cancelled = true;
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }

            return result;
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task RejectAllFilter_CommitsWithoutYieldingApplicationBatch(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string group = $"buffered-batch-filter-{Guid.NewGuid():N}";
        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync(cancellationToken))
        {
            for (int i = 0; i < 3; i++)
            {
                await producer.ProduceAsync(topic, "key", "value", cancellationToken);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(1)
            .WithAutoCommitInterval(TimeSpan.FromMilliseconds(100))
            .WithRecordFilter(new RejectAllRecords())
            .BuildAsync(cancellationToken);
        consumer.Subscribe(topic);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task batches = DrainBatchesAsync();
        try
        {
            var partition = new TopicPartition(topic, 0);
            while (await consumer.GetCommittedOffsetAsync(partition, cancellationToken) != 3)
            {
                await Task.Delay(50, cancellationToken);
            }
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await batches;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task DrainBatchesAsync()
        {
            await foreach (IReadOnlyList<ConsumeResult<string, string>> _ in consumer.ConsumeAsync(stop.Token).Batch(8, stop.Token))
            {
                throw new InvalidOperationException("An all-rejecting filter must not yield a batch.");
            }
        }
    }

    private sealed class RejectAllRecords : IConsumerRecordFilter
    {
        public bool ShouldDeserialize(in ConsumerRecordFilterContext record)
        {
            return false;
        }
    }

    private ValueTask<IKafkaConsumer<string, string>> CreateConsumerAsync(string group, CancellationToken cancellationToken)
    {
        return Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(group)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(1)
            .WithAutoCommitInterval(TimeSpan.FromMilliseconds(100))
            .BuildAsync(cancellationToken);
    }
}
