using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Records for a partition that the topic does not have, or whose leader is unknown (#4651).
/// </summary>
public sealed class ProducerUnknownPartitionTests
{
    private const string Topic = "test-topic";
    private const int MissingPartition = 7;

    [Test]
    [Timeout(30_000)]
    public async Task Ready_MissingPartitionPastDeliveryTimeout_FailsEveryExpiredBatch(CancellationToken cancellationToken)
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(deliveryTimeoutMs: 1));
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        await using MetadataManager metadata = CreateMetadata(partitionCount: 1);
        var acknowledged = new List<(TopicPartition Partition, long Offset, int Count, Exception? Exception)>();
        accumulator.OnUnsentBatchExpired = (partition, offset, _, count, exception) =>
            acknowledged.Add((partition, offset, count, exception));

        // The first append seals its batch. The second batch is sealed when the third record does
        // not fit, and the third stays open while the others are queued.
        ValueTask<RecordMetadata> first = Append(accumulator, pool, MissingPartition);
        ValueTask<RecordMetadata> second = Append(accumulator, pool, MissingPartition);
        ValueTask<RecordMetadata> third = Append(accumulator, pool, MissingPartition);
        await Assert.That(accumulator.DispatchQueuedBatchCount).IsEqualTo(2);
        WaitPastOneMillisecond();

        var readyNodes = new HashSet<int>();
        (_, bool unknownLeadersExist) = accumulator.Ready(metadata, readyNodes);

        KafkaTimeoutException? firstFailure = await Assert.ThrowsAsync<KafkaTimeoutException>(async () => await first);
        await Assert.ThrowsAsync<KafkaTimeoutException>(async () => await second);
        await Assert.That(firstFailure!.TimeoutKind).IsEqualTo(TimeoutKind.Delivery);
        await Assert.That(firstFailure.Configured).IsEqualTo(TimeSpan.FromMilliseconds(1));
        await Assert.That(firstFailure.Message).Contains(
            $"partition {MissingPartition} of topic '{Topic}' does not exist (partition count: 1)");
        await Assert.That(firstFailure.Message).DoesNotContain("orphaned");
        await Assert.That(unknownLeadersExist).IsFalse();
        await Assert.That(readyNodes).IsEmpty();
        await Assert.That(accumulator.DispatchQueuedBatchCount).IsEqualTo(0);
        await Assert.That(third.IsCompleted).IsFalse();

        // The linger pass seals the open batch, which is past its deadline too.
        await accumulator.ExpireLingerAsync(cancellationToken);
        accumulator.Ready(metadata, readyNodes);
        KafkaTimeoutException? thirdFailure = await Assert.ThrowsAsync<KafkaTimeoutException>(async () => await third);
        await Assert.That(accumulator.HasPendingWork()).IsFalse();

        var partition = new TopicPartition(Topic, MissingPartition);
        await Assert.That(acknowledged.Sum(static entry => entry.Count)).IsEqualTo(3);
        await Assert.That(acknowledged.All(entry => entry.Partition == partition && entry.Offset == -1)).IsTrue();
        await Assert.That(acknowledged[^1].Exception).IsSameReferenceAs(thirdFailure);
    }

    [Test]
    public async Task Ready_ExistingPartitionWithoutLeaderPastDeliveryTimeout_FailsBatch()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(deliveryTimeoutMs: 1));
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        await using MetadataManager metadata = CreateMetadata(partitionCount: 1, leaderId: -1);

        ValueTask<RecordMetadata> produce = Append(accumulator, pool, partition: 0);
        WaitPastOneMillisecond();
        accumulator.Ready(metadata, []);

        KafkaTimeoutException? failure = await Assert.ThrowsAsync<KafkaTimeoutException>(async () => await produce);
        await Assert.That(failure!.Message).Contains($"partition 0 of topic '{Topic}' has no known leader");
    }

    [Test]
    public async Task Ready_FireAndForgetRecordPastDeliveryTimeout_LogsWarning()
    {
        var logger = new CapturingLogger();
        await using var accumulator = new RecordAccumulator(CreateOptions(deliveryTimeoutMs: 1), logger: logger);
        await using MetadataManager metadata = CreateMetadata(partitionCount: 1);

        bool appended = await accumulator.AppendFromSpansAsync(
            Topic, MissingPartition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            keyData: default, keyIsNull: true, valueData: "value"u8, valueIsNull: false,
            headers: null, headerCount: 0, callback: null, CancellationToken.None);
        await Assert.That(appended).IsTrue();
        WaitPastOneMillisecond();
        await accumulator.ExpireLingerAsync(CancellationToken.None);
        accumulator.Ready(metadata, []);

        await Assert.That(accumulator.HasPendingWork()).IsFalse();
        string[] warnings = logger.Messages
            .Where(static entry => entry.Level == LogLevel.Warning)
            .Select(static entry => entry.Message)
            .ToArray();
        await Assert.That(warnings).IsEquivalentTo(
        [
            $"Delivery timeout (1 ms) exceeded for {Topic}-{MissingPartition}, failing 1 records: " +
            $"partition {MissingPartition} of topic '{Topic}' does not exist (partition count: 1)."
        ]);
    }

    [Test]
    public async Task Ready_PartitionAddedBeforeDeliveryTimeout_KeepsAndRoutesBatch()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(deliveryTimeoutMs: 120_000));
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        await using MetadataManager metadata = CreateMetadata(partitionCount: 1);

        ValueTask<RecordMetadata> produce = Append(accumulator, pool, MissingPartition);
        var readyNodes = new HashSet<int>();
        (_, bool unknownLeadersExist) = accumulator.Ready(metadata, readyNodes);

        await Assert.That(unknownLeadersExist).IsTrue();
        await Assert.That(readyNodes).IsEmpty();
        await Assert.That(produce.IsCompleted).IsFalse();

        UpdateMetadata(metadata, MissingPartition + 1, leaderId: 1);
        (_, unknownLeadersExist) = accumulator.Ready(metadata, readyNodes);
        await Assert.That(unknownLeadersExist).IsFalse();
        await Assert.That(readyNodes).IsEquivalentTo([1]);

        var drained = new Dictionary<int, List<ReadyBatch>>();
        accumulator.Drain(metadata, readyNodes, int.MaxValue, drained, new Stack<List<ReadyBatch>>());
        ReadyBatch batch = drained[1][0];
        batch.CompleteSend(baseOffset: 3, DateTimeOffset.UtcNow);
        accumulator.ReleaseBatchMemory(batch);
        accumulator.OnBatchExitsPipeline(batch);
        accumulator.ReturnReadyBatch(batch);

        await Assert.That((await produce).Offset).IsEqualTo(3);
    }

    [Test]
    [Timeout(60_000)]
    public async Task ProduceAsync_MetadataRefreshHangs_StillFailsAtDeliveryTimeout(CancellationToken cancellationToken)
    {
        await using KafkaProducer<string, string> producer = CreateReadyProducer();
        MetadataManager metadata = GetField<MetadataManager>(producer, "_metadataManager");
        SemaphoreSlim refreshLock = GetField<SemaphoreSlim>(metadata, "_refreshLock");
        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            // The 3x orphan sweep would fail the record too, with another message.
            KafkaTimeoutException? failure = await Assert.ThrowsAsync<KafkaTimeoutException>(
                async () => await producer.ProduceAsync(Message(MissingPartition), cancellationToken));
            await Assert.That(failure!.Message).Contains(
                $"partition {MissingPartition} of topic '{Topic}' does not exist");
        }
        finally
        {
            refreshLock.Release();
        }
    }

    [Test]
    public async Task ProduceAsync_NegativePartition_IsRejectedWithoutAppending()
    {
        await using KafkaProducer<string, string> producer = CreateReadyProducer();
        await producer.StopSenderLoopsForTestingAsync();

        ValueTask<RecordMetadata> message = producer.ProduceAsync(Message(-1));
        ValueTask<RecordMetadata> fields = ((IProducerFastPath<string, string>)producer).ProduceAsync(
            Topic, "key", "value", headers: null, partition: -1, timestamp: null, CancellationToken.None);

        await Assert.That(message.IsFaulted).IsTrue();
        await Assert.That(fields.IsFaulted).IsTrue();
        ArgumentOutOfRangeException? failure =
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await message);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await fields);
        await Assert.That(failure!.ParamName).IsEqualTo("partition");
        await Assert.That(failure.ActualValue).IsEqualTo(-1);
        await Assert.That(producer.RecordAccumulator.HasPendingWork()).IsFalse();
    }

    [Test]
    public async Task FireAsync_NegativePartition_IsRejectedWithoutAppending()
    {
        await using KafkaProducer<string, string> producer = CreateReadyProducer();
        await producer.StopSenderLoopsForTestingAsync();
        var fastPath = (IProducerFastPath<string, string>)producer;
        var failures = new ConcurrentQueue<Exception?>();

        await producer.FireAsync(Message(-1));
        await fastPath.FireAsync(Topic, "key", "value", null, -1, null, deliveryHandler: null);
        await producer.FireAsync(Message(-1), (_, exception) => failures.Enqueue(exception));
        await fastPath.FireAsync(Topic, "key", "value", null, -1, null, (_, exception) => failures.Enqueue(exception));

        await Assert.That(failures.Count).IsEqualTo(2);
        await Assert.That(failures.All(static failure => failure is ArgumentOutOfRangeException)).IsTrue();
        await Assert.That(producer.RecordAccumulator.HasPendingWork()).IsFalse();
    }

    private static ProducerMessage<string, string> Message(int partition)
    {
        return new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value",
            Partition = partition
        };
    }

    private static ProducerOptions CreateOptions(int deliveryTimeoutMs)
    {
        return new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 0,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = deliveryTimeoutMs,
            CloseTimeoutMs = 1000
        };
    }

    private static KafkaProducer<string, string> CreateReadyProducer()
    {
        var producer = new KafkaProducer<string, string>(
            CreateOptions(deliveryTimeoutMs: 1000), Serializers.String, Serializers.String);
        UpdateMetadata(GetField<MetadataManager>(producer, "_metadataManager"), partitionCount: 1, leaderId: 1);
        typeof(KafkaProducer<string, string>)
            .GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(producer, true);
        return producer;
    }

    private static T GetField<T>(object target, string name)
    {
        return (T)target.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(target)!;
    }

    private static ValueTask<RecordMetadata> Append(
        RecordAccumulator accumulator,
        ValueTaskSourcePool<RecordMetadata> pool,
        int partition)
    {
        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
        ValueTask<RecordMetadata> task = completion.Task;

        // Two records do not fit in one batch. LingerMs = 0: with nothing queued, an awaited
        // append seals its batch inline.
        var value = new PooledMemory(ProducerDataPool.BytePool.Rent(3000), 3000);
        bool appended = accumulator.TryAppendWithCompletion(
            Topic, partition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null, value, null, 0, completion);
        return appended ? task : throw new InvalidOperationException("The record was not appended.");
    }

    private static void WaitPastOneMillisecond()
    {
        long start = Stopwatch.GetTimestamp();
        SpinWait.SpinUntil(() => Stopwatch.GetElapsedTime(start) > TimeSpan.FromMilliseconds(2));
    }

    private static MetadataManager CreateMetadata(int partitionCount, int leaderId = 1)
    {
        var metadata = new MetadataManager(connectionPool: null!, bootstrapServers: ["localhost:9092"]);
        UpdateMetadata(metadata, partitionCount, leaderId);
        return metadata;
    }

    private static void UpdateMetadata(MetadataManager metadata, int partitionCount, int leaderId)
    {
        metadata.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions = Enumerable.Range(0, partitionCount)
                        .Select(partition => new PartitionMetadata
                        {
                            ErrorCode = leaderId < 0 ? ErrorCode.LeaderNotAvailable : ErrorCode.None,
                            PartitionIndex = partition,
                            LeaderId = leaderId,
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        })
                        .ToList()
                }
            ]
        });
    }
}
