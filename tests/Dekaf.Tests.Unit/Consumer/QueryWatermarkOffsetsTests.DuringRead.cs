using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Extensions.HealthChecks;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Position, lag and health checks run on any thread while the application reads, so they must
/// neither change the consumer nor use the queue of fetched records, which the read owns.
/// </summary>
public sealed partial class QueryWatermarkOffsetsTests
{
    private const long EndOffset = 42;

    private static readonly TopicPartition s_readPartition = new(Topic, Partition);

    [Test]
    [Arguments(OffsetCommitMode.Auto)]
    [Arguments(OffsetCommitMode.Manual)]
    public async Task HealthCheck_WhileRecordIsProcessed_ReportsLagWithoutChangingPositions(OffsetCommitMode commitMode)
    {
        await using KafkaConsumer<string, string> consumer = await CreateReadingConsumerAsync(commitMode);
        ConcurrentDictionary<TopicPartition, long> positions = GetField<ConcurrentDictionary<TopicPartition, long>>(consumer, "_positions");
        ConcurrentDictionary<TopicPartition, int> epochs = GetField<ConcurrentDictionary<TopicPartition, int>>(consumer, "_lastConsumedLeaderEpochs");
        KeyValuePair<TopicPartition, long>[] positionsBefore = positions.ToArray();
        KeyValuePair<TopicPartition, int>[] epochsBefore = epochs.ToArray();
        var healthCheck = new DekafConsumerHealthCheck<string, string>(consumer, new DekafConsumerHealthCheckOptions());

        HealthCheckResult result = await RunWithoutFetchQueueAsync(
            consumer,
            () => healthCheck.CheckHealthAsync(new HealthCheckContext()));

        await Assert.That(result.Exception).IsNull();
        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["MaxLag"]).IsEqualTo(EndOffset - 12);
        await Assert.That(positions.ToArray()).IsEquivalentTo(positionsBefore);
        await Assert.That(epochs.ToArray()).IsEquivalentTo(epochsBefore);
    }

    [Test]
    [Arguments(OffsetCommitMode.Auto)]
    [Arguments(OffsetCommitMode.Manual)]
    public async Task PositionAndLag_WhileRecordIsProcessed_DoNotUseTheFetchQueue(OffsetCommitMode commitMode)
    {
        await using KafkaConsumer<string, string> consumer = await CreateReadingConsumerAsync(commitMode);

        (long? position, long? queriedLag, long? cachedLag) = await RunWithoutFetchQueueAsync(
            consumer,
            async () => (
                consumer.GetPosition(s_readPartition),
                await consumer.QueryCurrentLagAsync(s_readPartition),
                consumer.GetCurrentLag(s_readPartition)));

        await Assert.That(position).IsEqualTo(12);
        await Assert.That(queriedLag).IsEqualTo(EndOffset - 12);
        await Assert.That(cachedLag).IsEqualTo(EndOffset - 12);
    }

    [Test]
    public async Task Seek_StopsPublishingTheHeadFetchBeforeDisposingIt()
    {
        // A disposed fetch returns to a shared pool, so another consumer can reuse it at once.
        KafkaConsumer<string, string>? reading = null;
        object? publishedAtDispose = "not disposed";
        var memory = new CallbackMemory(
            () => publishedAtDispose = GetRawField(reading!, "_headFetch"));
        await using KafkaConsumer<string, string> consumer =
            await CreateReadingConsumerAsync(OffsetCommitMode.Manual, memory);
        reading = consumer;
        await Assert.That(GetRawField(consumer, "_headFetch")).IsNotNull();

        consumer.Seek(new TopicPartitionOffset(Topic, Partition, 30));

        await Assert.That(publishedAtDispose).IsNull();
        await Assert.That(consumer.GetPosition(s_readPartition)).IsEqualTo(30);
    }

    /// <summary>Reads offsets 10 and 11 of a longer fetch, with offset 11 still in process.</summary>
    private static async Task<KafkaConsumer<string, string>> CreateReadingConsumerAsync(
        OffsetCommitMode commitMode,
        IPooledMemory? memory = null)
    {
        var connection = new LeaseTrackingConnection
        {
            SendHandler = static request => ValueTask.FromResult(CreateListOffsetsResponse(
                request,
                request.Topics[0].Partitions[0].Timestamp == LatestOffsetTimestamp ? EndOffset : null))
        };
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        connectionPool.GetConnectionByIndexAsync(0, 1, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult<IKafkaConnection>(connection));
        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        metadataManager.Metadata.Update(CreateMetadataResponse());

        // No group: the read needs no coordinator, and the health check evaluates lag only.
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                OffsetCommitMode = commitMode,
                QueuedMinMessages = 1
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager);
        SetInitialized(consumer);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, Partition, 10)]);

        var fetch = PendingFetchData.Create(
            Topic,
            Partition,
            [
                new RecordBatch
                {
                    BaseOffset = 10,
                    LastOffsetDelta = 3,
                    PartitionLeaderEpoch = 7,
                    Records = Enumerable.Range(0, 4)
                        .Select(static delta => new Record
                        {
                            OffsetDelta = delta,
                            IsKeyNull = true,
                            Value = Encoding.UTF8.GetBytes($"value-{delta}")
                        })
                        .ToArray()
                }
            ]);
        if (memory is not null)
        {
            fetch.SetMemoryOwner(memory);
        }

        typeof(KafkaConsumer<string, string>)
            .GetMethod("EnqueuePendingFetch", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [fetch]);
        for (long offset = 10; offset <= 11; offset++)
        {
            ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(10));
            await Assert.That(result!.Value.Offset).IsEqualTo(offset);
        }

        return consumer;
    }

    /// <summary>
    /// Runs <paramref name="action"/> with an empty queue, as another thread can see it while the read
    /// changes the queue. A call that uses the queue then misses the fetch in process.
    /// </summary>
    private static async Task<T> RunWithoutFetchQueueAsync<T>(
        KafkaConsumer<string, string> consumer,
        Func<Task<T>> action)
    {
        Queue<PendingFetchData> queue = GetField<Queue<PendingFetchData>>(consumer, "_pendingFetches");
        PendingFetchData head = queue.Dequeue();
        try
        {
            return await action();
        }
        finally
        {
            queue.Enqueue(head);
        }
    }

    private static T GetField<T>(KafkaConsumer<string, string> consumer, string name)
    {
        return (T)GetRawField(consumer, name)!;
    }

    private static object? GetRawField(KafkaConsumer<string, string> consumer, string name)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{name} field not found.");
        return field.GetValue(consumer);
    }

    private sealed class CallbackMemory(Action onDispose) : IPooledMemory
    {
        public ReadOnlyMemory<byte> Memory => ReadOnlyMemory<byte>.Empty;

        public void Dispose()
        {
            onDispose();
        }
    }
}
