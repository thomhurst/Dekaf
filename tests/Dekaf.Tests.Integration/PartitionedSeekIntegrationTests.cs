using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
public sealed class PartitionedSeekIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const int RecordCount = 10;

    [Test]
    public async Task SeekAsync_ReplaysPartitionWhileProcessingRuns()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        var partition = new TopicPartition(topic, 0);

        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            for (int i = 0; i < RecordCount; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = $"key-{i}",
                    Value = $"value-{i}"
                }, CancellationToken.None);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"partitioned-seek-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        var control = new PartitionedProcessingControl();
        var received = new ConcurrentQueue<long>();
        int lastRecordSeen = 0;
        TaskCompletionSource[] passes = new[] { NewCompletionSource(), NewCompletionSource(), NewCompletionSource() };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task runTask = consumer.RunPartitionedAsync(
            (_, message, _) =>
            {
                received.Enqueue(message.Offset);
                if (message.Offset == RecordCount - 1)
                {
                    int pass = Interlocked.Increment(ref lastRecordSeen) - 1;
                    if (pass < passes.Length)
                    {
                        passes[pass].TrySetResult();
                    }
                }

                return ValueTask.CompletedTask;
            },
            new PartitionedProcessingOptions
            {
                Control = control,
                MaxBufferedRecordsPerPartition = 4,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedOnRevoke
            },
            cts.Token).AsTask();

        await passes[0].Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await control.SeekAsync(new TopicPartitionOffset(topic, 0, 4), cts.Token).ConfigureAwait(false);
        // The seek commits its target, so a restart would replay from the same position.
        long? committedAfterSeek = await consumer.GetCommittedOffsetAsync(partition, cts.Token).ConfigureAwait(false);
        await passes[1].Task.WaitAsync(cts.Token).ConfigureAwait(false);

        await control.SeekAsync(new TopicPartitionTimestamp(partition, TopicPartitionTimestamp.Earliest), cts.Token)
            .ConfigureAwait(false);
        await passes[2].Task.WaitAsync(cts.Token).ConfigureAwait(false);

        InvalidOperationException? unassigned = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await control.SeekAsync(new TopicPartitionOffset(topic, 5, 0), cts.Token).ConfigureAwait(false));

        await cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        IEnumerable<int> expected = Enumerable.Range(0, RecordCount)
            .Concat(Enumerable.Range(4, RecordCount - 4))
            .Concat(Enumerable.Range(0, RecordCount));
        await Assert.That(string.Join(",", received)).IsEqualTo(string.Join(",", expected));
        await Assert.That(committedAfterSeek).IsEqualTo(4);
        await Assert.That(unassigned!.Message).Contains("not assigned");
        await Assert.That(await consumer.GetCommittedOffsetAsync(partition, CancellationToken.None))
            .IsEqualTo(RecordCount);
    }

    [Test]
    public async Task SeekAsync_ParkedHandlerLeavesThroughStopRequestedTokenAndRecordReplays()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);

        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync())
        {
            for (int i = 0; i < 2; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = 0,
                    Key = "key",
                    Value = $"value-{i}"
                }, CancellationToken.None);
            }
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"partitioned-parked-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        var control = new PartitionedProcessingControl();
        var received = new ConcurrentQueue<long>();
        TaskCompletionSource parked = NewCompletionSource();
        TaskCompletionSource replayed = NewCompletionSource();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task runTask = consumer.RunPartitionedAsync(
            async (context, message, _) =>
            {
                received.Enqueue(message.Offset);
                if (message.Offset != 1)
                {
                    return;
                }

                if (parked.TrySetResult())
                {
                    await Task.Delay(Timeout.Infinite, context.StopRequestedToken).ConfigureAwait(false);
                }
                else
                {
                    replayed.TrySetResult();
                }
            },
            new PartitionedProcessingOptions
            {
                Ordering = PartitionedProcessingOrder.Key,
                Control = control,
                CommitPolicy = PartitionCommitPolicy.CommitCompletedPeriodically,
                // Longer than the test deadline: the seek must not wait for the timeout.
                StopTimeout = TimeSpan.FromMinutes(5)
            },
            cts.Token).AsTask();

        await parked.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await control.SeekAsync(new TopicPartitionOffset(topic, 0, 0), cts.Token).ConfigureAwait(false);
        await replayed.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await Assert.That(runTask.IsCompleted).IsFalse();

        await cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        await Assert.That(string.Join(",", received)).IsEqualTo("0,1,0,1");
    }

    private static TaskCompletionSource NewCompletionSource()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
