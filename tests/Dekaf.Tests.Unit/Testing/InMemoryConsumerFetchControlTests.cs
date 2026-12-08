using System.Collections.Concurrent;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// After <see cref="IConsumerFetchControl.StopFetching"/>, the in-memory consumer delivers only the
/// records that were in the log at that moment.
/// </summary>
public sealed class InMemoryConsumerFetchControlTests
{
    private const string Topic = "orders";
    private static readonly TopicPartition s_partition = new(Topic, 0);
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromSeconds(20);

    [Test]
    public async Task HostedService_StopAsync_WhileRecordsKeepArriving_ProcessesOnlyRecordsFromBeforeTheStop()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new InMemoryConsumerOptions { GroupId = "workers", AutoOffsetReset = AutoOffsetReset.Earliest });
        services.AddDekafInMemory();
        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        await ProduceAsync(producer, "first", "second", "third");
        await using var service = new ProducingConsumerService(consumer, producer);

        await service.StartAsync(CancellationToken.None);
        await service.FirstRecordEntered.Task.WaitAsync(s_testTimeout);
        Task stopping = service.StopAsync(CancellationToken.None);
        await ProduceAsync(producer, "late");
        service.ReleaseFirstRecord.SetResult();
        // Each handled record produces another one, so a drain that fetches never runs out.
        await stopping.WaitAsync(s_testTimeout);

        await Assert.That(service.Processed.ToArray()).IsEquivalentTo(["first", "second", "third"]);
        await Assert.That(await consumer.GetCommittedOffsetAsync(s_partition)).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumeOneAsync_AfterStopFetching_ReturnsRecordsFromBeforeTheStopThenNullWithoutWaiting(
        bool asyncDeserialization)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceAsync(producer, "first", "second");
        await using InMemoryConsumer<string, string> consumer = asyncDeserialization
            ? new InMemoryConsumer<string, string>(
                cluster, Serializers.String, new AsyncStringDeserializer(), CreateOptions())
            : new InMemoryConsumer<string, string>(cluster, CreateOptions());
        consumer.Assign(s_partition);

        StopFetching(consumer);
        await ProduceAsync(producer, "late");
        // A repeated stop, as the hosted service makes, does not include the later record.
        StopFetching(consumer);

        await Assert.That((await ConsumeOneAsync(consumer))!.Value.Value).IsEqualTo("first");
        await Assert.That((await ConsumeOneAsync(consumer))!.Value.Value).IsEqualTo("second");
        await Assert.That(await ConsumeOneAsync(consumer)).IsNull();
        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(2);
    }

    [Test]
    public async Task StopFetching_EndsAWaitingConsumeOneCall()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic);
        await using var consumer = new InMemoryConsumer<string, string>(cluster, CreateOptions());
        consumer.Assign(s_partition);
        Task<ConsumeResult<string, string>?> waiting = consumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan).AsTask();
        await Assert.That(waiting.IsCompleted).IsFalse();

        StopFetching(consumer);

        await Assert.That(await waiting.WaitAsync(s_testTimeout)).IsNull();
    }

    [Test]
    public async Task ConsumeAsync_StopFetchingPausesTheRunningStream_AndANewStreamResumes()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceAsync(producer, "first", "second");
        await using var consumer = new InMemoryConsumer<string, string>(cluster, CreateOptions());
        consumer.Assign(s_partition);

        using var stopStream = new CancellationTokenSource();
        await using (IAsyncEnumerator<ConsumeResult<string, string>> stream =
                     consumer.ConsumeAsync(stopStream.Token).GetAsyncEnumerator())
        {
            await Assert.That(await stream.MoveNextAsync()).IsTrue();
            StopFetching(consumer);
            await ProduceAsync(producer, "late");
            await Assert.That(await stream.MoveNextAsync()).IsTrue();
            await Assert.That(stream.Current.Value).IsEqualTo("second");

            // The stream waits instead of delivering the later record or ending.
            Task<bool> next = stream.MoveNextAsync().AsTask();
            await Assert.That(next.IsCompleted).IsFalse();
            await stopStream.CancelAsync();
            await Assert.That(async () => await next.WaitAsync(s_testTimeout)).Throws<OperationCanceledException>();
        }

        await using IAsyncEnumerator<ConsumeResult<string, string>> resumed = consumer.ConsumeAsync().GetAsyncEnumerator();
        await Assert.That(await resumed.MoveNextAsync().AsTask().WaitAsync(s_testTimeout)).IsTrue();
        await Assert.That(resumed.Current.Value).IsEqualTo("late");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BatchStream_StopFetchingLimitsTheRunningStream_AndANewStreamResumes(bool raw)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, 2);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceToPartitionAsync(producer, 0, 1);
        await ProduceToPartitionAsync(producer, 1, 2);
        await using var consumer = new InMemoryConsumer<string, string>(cluster, CreateOptions());
        consumer.Assign(s_partition, new TopicPartition(Topic, 1));

        await using (IAsyncEnumerator<int> counts = CountBatchesAsync(consumer, raw).GetAsyncEnumerator())
        {
            await Assert.That(await counts.MoveNextAsync()).IsTrue();
            await Assert.That(counts.Current).IsEqualTo(1);
            StopFetching(consumer);
            await ProduceToPartitionAsync(producer, 1, 3);

            await Assert.That(await counts.MoveNextAsync()).IsTrue();
            await Assert.That(counts.Current).IsEqualTo(2);
        }

        // The abandoned batch is redelivered together with the records from after the stop.
        await using IAsyncEnumerator<int> resumed = CountBatchesAsync(consumer, raw).GetAsyncEnumerator();
        await Assert.That(await resumed.MoveNextAsync().AsTask().WaitAsync(s_testTimeout)).IsTrue();
        await Assert.That(resumed.Current).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task StopFetching_PartitionGainedFromAnotherMember_HasNothingBuffered()
    {
        InMemoryKafkaCluster cluster = await CreateTwoPartitionClusterAsync();
        await using var consumer = new InMemoryConsumer<string, string>(cluster, CreateOptions("workers"));
        await using var other = new InMemoryConsumer<string, string>(cluster, CreateOptions("workers"));
        consumer.Subscribe(Topic);
        other.Subscribe(Topic);
        TopicPartition owned = consumer.Assignment.Single();

        StopFetching(consumer);
        other.Unsubscribe();
        await Assert.That(consumer.Assignment.Count).IsEqualTo(2);

        ConsumeResult<string, string>? buffered = await ConsumeOneAsync(consumer);
        await Assert.That(buffered!.Value.Partition).IsEqualTo(owned.Partition);
        await Assert.That(await ConsumeOneAsync(consumer)).IsNull();

        // A new stream fetches from the gained partition.
        await using IAsyncEnumerator<ConsumeResult<string, string>> resumed = consumer.ConsumeAsync().GetAsyncEnumerator();
        await Assert.That(await resumed.MoveNextAsync().AsTask().WaitAsync(s_testTimeout)).IsTrue();
        await Assert.That(resumed.Current.Partition).IsNotEqualTo(owned.Partition);
    }

    [Test]
    public async Task StopFetching_PartitionLostAndRegained_HasNothingBuffered()
    {
        InMemoryKafkaCluster cluster = await CreateTwoPartitionClusterAsync();
        await using var consumer = new InMemoryConsumer<string, string>(cluster, CreateOptions("workers"));
        await using var other = new InMemoryConsumer<string, string>(cluster, CreateOptions("workers"));
        consumer.Subscribe(Topic);
        await Assert.That(consumer.Assignment.Count).IsEqualTo(2);

        StopFetching(consumer);
        other.Subscribe(Topic);
        TopicPartition kept = consumer.Assignment.Single();
        other.Unsubscribe();
        await Assert.That(consumer.Assignment.Count).IsEqualTo(2);

        ConsumeResult<string, string>? buffered = await ConsumeOneAsync(consumer);
        await Assert.That(buffered!.Value.Partition).IsEqualTo(kept.Partition);
        await Assert.That(await ConsumeOneAsync(consumer)).IsNull();
    }

    [Test]
    [Arguments("IncrementalUnassign")]
    [Arguments("IncrementalAssign")]
    [Arguments("Unassign")]
    [Arguments("Unsubscribe")]
    [Arguments("Seek")]
    [Arguments("SeekToBeginning")]
    public async Task StopFetching_PartitionReassignedOrRepositioned_HasNothingBufferedUntilANewStream(string transition)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceAsync(producer, "first", "second");
        await using var consumer = new InMemoryConsumer<string, string>(cluster, CreateOptions("group"));
        consumer.Assign(s_partition);
        var start = new TopicPartitionOffset(Topic, 0, 0);

        StopFetching(consumer);
        switch (transition)
        {
            case "IncrementalUnassign":
                consumer.IncrementalUnassign([s_partition]);
                consumer.IncrementalAssign([start]);
                break;
            case "IncrementalAssign":
                consumer.IncrementalAssign([start]);
                break;
            case "Unassign":
                consumer.Unassign();
                consumer.IncrementalAssign([start]);
                break;
            case "Unsubscribe":
                consumer.Unsubscribe();
                consumer.Subscribe(Topic);
                break;
            case "Seek":
                consumer.Seek(start);
                break;
            case "SeekToBeginning":
                consumer.SeekToBeginning(s_partition);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(transition), transition, null);
        }

        await Assert.That(await ConsumeOneAsync(consumer)).IsNull();

        await using IAsyncEnumerator<ConsumeResult<string, string>> resumed = consumer.ConsumeAsync().GetAsyncEnumerator();
        await Assert.That(await resumed.MoveNextAsync().AsTask().WaitAsync(s_testTimeout)).IsTrue();
        await Assert.That(resumed.Current.Value).IsEqualTo("first");
    }

    [Test]
    public async Task StopFetching_AssignOfTheSamePartition_KeepsItsRecordsBuffered()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceAsync(producer, "first", "second");
        await using var consumer = new InMemoryConsumer<string, string>(cluster, CreateOptions());
        consumer.Assign(s_partition);

        StopFetching(consumer);
        consumer.Assign(s_partition);

        await Assert.That((await ConsumeOneAsync(consumer))!.Value.Value).IsEqualTo("first");
        await Assert.That((await ConsumeOneAsync(consumer))!.Value.Value).IsEqualTo("second");
        await Assert.That(await ConsumeOneAsync(consumer)).IsNull();
    }

    [Test]
    public async Task StopFetching_RepositioningOnePartition_KeepsTheOtherBuffered()
    {
        InMemoryKafkaCluster cluster = await CreateTwoPartitionClusterAsync();
        await using var consumer = new InMemoryConsumer<string, string>(cluster, CreateOptions());
        consumer.Assign(s_partition, new TopicPartition(Topic, 1));

        StopFetching(consumer);
        consumer.IncrementalUnassign([s_partition]);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        ConsumeResult<string, string>? buffered = await ConsumeOneAsync(consumer);
        await Assert.That(buffered!.Value.Partition).IsEqualTo(1);
        await Assert.That(await ConsumeOneAsync(consumer)).IsNull();
    }

    private static async Task<InMemoryKafkaCluster> CreateTwoPartitionClusterAsync()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, 2);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await ProduceToPartitionAsync(producer, 0, 1);
        await ProduceToPartitionAsync(producer, 1, 1);
        return cluster;
    }

    private static async IAsyncEnumerable<int> CountBatchesAsync(InMemoryConsumer<string, string> consumer, bool raw)
    {
        if (raw)
        {
            await foreach (ConsumeRawBatch batch in consumer.ConsumeRawBatchAsync())
            {
                int count = 0;
                foreach (ConsumeRawRecord _ in batch)
                {
                    count++;
                }

                yield return count;
            }
        }
        else
        {
            await foreach (ConsumeBatch<string, string> batch in consumer.ConsumeBatchAsync())
            {
                int count = 0;
                foreach (ConsumeResult<string, string> _ in batch)
                {
                    count++;
                }

                yield return count;
            }
        }
    }

    private static InMemoryConsumerOptions CreateOptions(string? groupId = null)
    {
        return new InMemoryConsumerOptions { GroupId = groupId, AutoOffsetReset = AutoOffsetReset.Earliest };
    }

    private static void StopFetching(IKafkaConsumer<string, string> consumer)
    {
        ((IConsumerFetchControl)consumer).StopFetching();
    }

    private static Task<ConsumeResult<string, string>?> ConsumeOneAsync(InMemoryConsumer<string, string> consumer)
    {
        // An infinite consume timeout: only the stop can end a call that finds no record.
        return consumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan).AsTask().WaitAsync(s_testTimeout);
    }

    private static async Task ProduceAsync(IKafkaProducer<string, string> producer, params string[] values)
    {
        foreach (string value in values)
        {
            await producer.ProduceAsync(Topic, "key", value);
        }
    }

    private static async Task ProduceToPartitionAsync(IKafkaProducer<string, string> producer, int partition, int count)
    {
        for (int i = 0; i < count; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = Topic,
                Partition = partition,
                Key = "key",
                Value = $"p{partition}-{i}"
            });
        }
    }

    private sealed class AsyncStringDeserializer : IAsyncDeserializer<string>
    {
        public async ValueTask<string> DeserializeAsync(
            ReadOnlyMemory<byte> data, SerializationContext context, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return Encoding.UTF8.GetString(data.Span);
        }
    }

    private sealed class ProducingConsumerService(
        IKafkaConsumer<string, string> consumer,
        IKafkaProducer<string, string> producer)
        : KafkaConsumerService<string, string>(consumer, NullLogger.Instance)
    {
        internal TaskCompletionSource FirstRecordEntered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReleaseFirstRecord
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ConcurrentQueue<string> Processed
        {
            get;
        } = new();

        protected override IEnumerable<string> Topics => [Topic];

        protected override async ValueTask ProcessAsync(
            ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            Processed.Enqueue(result.Value);
            FirstRecordEntered.TrySetResult();
            await ReleaseFirstRecord.Task;
            await producer.ProduceAsync(Topic, "key", "from-handler", CancellationToken.None);
        }
    }
}
