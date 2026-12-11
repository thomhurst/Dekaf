using System.Buffers.Binary;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Per-record delivery details shared by ConsumeAsync and ConsumeOneAsync: built-in deserializers
/// decoded inline, the per-fetch active position publication, and the cached assignment check.
/// </summary>
public sealed partial class ConsumeOneFastPathTests
{
    [Test]
    public async Task BuiltInDeserializers_NullKeyAndNullValue_MatchEagerConstructor()
    {
        Record record = CreateRecord(0, "ignored", "ignored") with
        {
            IsKeyNull = true,
            Key = ReadOnlyMemory<byte>.Empty,
            IsValueNull = true,
            Value = ReadOnlyMemory<byte>.Empty,
        };

        await using KafkaConsumer<string, string> streamConsumer = CreateInitializedConsumer(
            PendingFetchData.Create(Topic, Partition, [CreateBatch(3, record)]));
        ConsumeResult<string, string> streamed = await ConsumeFirstAsync(streamConsumer);

        await using KafkaConsumer<string, string> pollConsumer = CreateInitializedConsumer(
            PendingFetchData.Create(Topic, Partition, [CreateBatch(3, record)]));
        ConsumeResult<string, string>? polled = await pollConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        // Serializers.String decodes a null value as an empty string; a null key is never decoded.
        foreach (ConsumeResult<string, string> result in new[] { streamed, polled!.Value })
        {
            await Assert.That(result.Offset).IsEqualTo(3L);
            await Assert.That(result.Key).IsNull();
            await Assert.That(result.IsKeyNull).IsTrue();
            await Assert.That(result.Value).IsEqualTo(string.Empty);
        }
    }

    [Test]
    public async Task BuiltInDeserializers_IntegerKeyAndValue_DecodeOnBothPaths()
    {
        Record record = CreateRecord(0, Int32Bytes(42), Int64Bytes(9_000_000_000L));

        await using KafkaConsumer<int, long> streamConsumer = CreateInitializedConsumer(
            Serializers.Int32,
            Serializers.Int64,
            PendingFetchData.Create(Topic, Partition, [CreateBatch(5, record)]));
        ConsumeResult<int, long> streamed = await ConsumeFirstAsync(streamConsumer);

        await using KafkaConsumer<int, long> pollConsumer = CreateInitializedConsumer(
            Serializers.Int32,
            Serializers.Int64,
            PendingFetchData.Create(Topic, Partition, [CreateBatch(5, record)]));
        ConsumeResult<int, long>? polled = await pollConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        foreach (ConsumeResult<int, long> result in new[] { streamed, polled!.Value })
        {
            await Assert.That(result.Offset).IsEqualTo(5L);
            await Assert.That(result.Key).IsEqualTo(42);
            await Assert.That(result.Value).IsEqualTo(9_000_000_000L);
            await Assert.That(result.Topic).IsEqualTo(Topic);
            await Assert.That(result.Timestamp.ToUnixTimeMilliseconds()).IsEqualTo(1_700_000_000_000L);
        }
    }

    [Test]
    public async Task BuiltInDeserializers_ShortIntegerKey_ReportsKeyOriginFromConsumeOne()
    {
        Record record = CreateRecord(0, new byte[] { 1, 2 }, Int64Bytes(1));
        await using KafkaConsumer<int, long> consumer = CreateInitializedConsumer(
            Serializers.Int32,
            Serializers.Int64,
            PendingFetchData.Create(Topic, Partition, [CreateBatch(9, record)]));

        RecordDeserializationException exception = (await Assert.That(async () =>
                await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1)))
            .Throws<RecordDeserializationException>())!;

        await Assert.That(exception.Origin).IsEqualTo(DeserializationExceptionOrigin.Key);
        await Assert.That(exception.Offset).IsEqualTo(9L);
    }

    [Test]
    public async Task BuiltInDeserializers_NullIntegerValue_ReportsValueOriginFromConsumeAsync()
    {
        Record record = CreateRecord(0, Int32Bytes(1), ReadOnlyMemory<byte>.Empty) with
        {
            IsValueNull = true,
        };
        await using KafkaConsumer<int, long> consumer = CreateInitializedConsumer(
            Serializers.Int32,
            Serializers.Int64,
            PendingFetchData.Create(Topic, Partition, [CreateBatch(11, record)]));

        RecordDeserializationException exception = (await Assert.That(async () =>
                await ConsumeFirstAsync(consumer))
            .Throws<RecordDeserializationException>())!;

        await Assert.That(exception.Origin).IsEqualTo(DeserializationExceptionOrigin.Value);
        await Assert.That(exception.Offset).IsEqualTo(11L);
    }

    [Test]
    public async Task BuiltInDeserializers_ConsumeBatch_DecodesKeysAndValuesLikeEagerConstructor()
    {
        Record nullKey = CreateRecord(1, ReadOnlyMemory<byte>.Empty, Int64Bytes(7)) with
        {
            IsKeyNull = true,
        };
        await using KafkaConsumer<int, long> intConsumer = CreateInitializedConsumer(
            Serializers.Int32,
            Serializers.Int64,
            PendingFetchData.Create(Topic, Partition,
                [CreateBatch(5, CreateRecord(0, Int32Bytes(42), Int64Bytes(9_000_000_000L)), nullKey)]));
        List<ConsumeResult<int, long>> integers = await ConsumeFirstBatchAsync(intConsumer);

        await Assert.That(integers.Count).IsEqualTo(2);
        await Assert.That(integers[0].Offset).IsEqualTo(5L);
        await Assert.That(integers[0].Key).IsEqualTo(42);
        await Assert.That(integers[0].Value).IsEqualTo(9_000_000_000L);
        await Assert.That(integers[0].Timestamp.ToUnixTimeMilliseconds()).IsEqualTo(1_700_000_000_000L);
        await Assert.That(integers[1].Key).IsEqualTo(0);
        await Assert.That(integers[1].IsKeyNull).IsTrue();
        await Assert.That(integers[1].Value).IsEqualTo(7L);

        Record nullString = CreateRecord(1, "ignored", "ignored") with
        {
            IsKeyNull = true,
            Key = ReadOnlyMemory<byte>.Empty,
            IsValueNull = true,
            Value = ReadOnlyMemory<byte>.Empty,
        };
        await using KafkaConsumer<string, string> stringConsumer = CreateInitializedConsumer(
            Serializers.String,
            Serializers.String,
            PendingFetchData.Create(Topic, Partition, [CreateBatch(3, CreateRecord(0, "k", "v"), nullString)]));
        List<ConsumeResult<string, string>> strings = await ConsumeFirstBatchAsync(stringConsumer);

        await Assert.That(strings.Count).IsEqualTo(2);
        await Assert.That(strings[0].Key).IsEqualTo("k");
        await Assert.That(strings[0].Value).IsEqualTo("v");
        // Serializers.String decodes a null value as an empty string; a null key is never decoded.
        await Assert.That(strings[1].Key).IsNull();
        await Assert.That(strings[1].IsKeyNull).IsTrue();
        await Assert.That(strings[1].Value).IsEqualTo(string.Empty);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BuiltInDeserializers_ConsumeBatchShortInteger_ReportsOriginAndRewinds(bool shortKey)
    {
        Record failing = shortKey
            ? CreateRecord(1, new byte[] { 1, 2 }, Int64Bytes(1))
            : CreateRecord(1, Int32Bytes(1), new byte[] { 1, 2, 3 });
        var fetch = PendingFetchData.Create(Topic, Partition,
            [CreateBatch(9, CreateRecord(0, Int32Bytes(1), Int64Bytes(1)), failing)]);
        await using KafkaConsumer<int, long> consumer = CreateInitializedConsumer(
            Serializers.Int32,
            Serializers.Int64,
            fetch);
        await using IAsyncEnumerator<ConsumeBatch<int, long>> batches =
            consumer.ConsumeBatchAsync(CancellationToken.None).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        RecordDeserializationException? exception = null;
        using (ConsumeBatch<int, long>.Enumerator records = batches.Current.GetEnumerator())
        {
            await Assert.That(records.MoveNext()).IsTrue();
            await Assert.That(records.Current.Offset).IsEqualTo(9L);
            try
            {
                records.MoveNext();
            }
            catch (RecordDeserializationException ex)
            {
                exception = ex;
            }

            await Assert.That(records.MoveNext()).IsFalse();
        }

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.Origin)
            .IsEqualTo(shortKey ? DeserializationExceptionOrigin.Key : DeserializationExceptionOrigin.Value);
        await Assert.That(exception.Offset).IsEqualTo(10L);

        // The failed record is rewound for redelivery: both positions point at it.
        Type consumerType = typeof(KafkaConsumer<int, long>);
        var tp = new TopicPartition(Topic, Partition);
        foreach (string field in new[] { "_positions", "_fetchPositions" })
        {
            var positions = (System.Collections.Concurrent.ConcurrentDictionary<TopicPartition, long>)consumerType
                .GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(consumer)!;
            await Assert.That(positions[tp]).IsEqualTo(10L);
        }
    }

    [Test]
    public async Task ActivePosition_AfterAnotherPartitionPublishes_RepublishesThisPartition()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(40,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"),
                CreateRecord(2, "c", "three"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(OffsetCommitMode.Auto, fetch);
        var partition = new TopicPartition(Topic, Partition);

        await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(41L);

        // Another partition takes the single active-position slot between two records of this fetch.
        PublishActiveConsumedPosition(consumer, new TopicPartition("other-topic", 3), position: 900, leaderEpoch: 0);

        await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(42L);
        await Assert.That(GetPrivateField<string>(consumer, "_activeConsumedTopic")).IsEqualTo(Topic);
    }

    [Test]
    public async Task ActivePosition_LeaderEpochChangeWithinFetch_PublishesNewEpoch()
    {
        RecordBatch first = CreateBatch(60, CreateRecord(0, "a", "one"));
        first.PartitionLeaderEpoch = 4;
        RecordBatch second = CreateBatch(61, CreateRecord(0, "b", "two"));
        second.PartitionLeaderEpoch = 5;
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            OffsetCommitMode.Auto,
            PendingFetchData.Create(Topic, Partition, [first, second]));

        await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
        await Assert.That(GetPrivateField<int>(consumer, "_activeConsumedLeaderEpoch")).IsEqualTo(4);

        await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
        await Assert.That(GetPrivateField<int>(consumer, "_activeConsumedLeaderEpoch")).IsEqualTo(5);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, Partition))).IsEqualTo(62L);
    }

    [Test]
    public async Task BufferedFastPath_AssignmentSnapshotWithoutHeadPartition_IsRejectedAfterCaching()
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(0, CreateRecord(0, "a", "one"), CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(fetch);
        MarkManualAssignmentCurrent(consumer);
        // The first poll settles the assignment change; the head fetch still holds a record.
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1)))!.Value.Value).IsEqualTo("one");

        await Assert.That(CanUseBufferedConsumeOneFastPath(consumer)).IsTrue();
        HashSet<TopicPartition> assigned = GetPrivateField<HashSet<TopicPartition>>(consumer, "_assignmentSnapshot");

        // A republished snapshot is a new instance, so the cached check for the head fetch is redone.
        SetPrivateField(consumer, "_assignmentSnapshot", new HashSet<TopicPartition> { new("other-topic", 0) });
        await Assert.That(CanUseBufferedConsumeOneFastPath(consumer)).IsFalse();

        SetPrivateField(consumer, "_assignmentSnapshot", new HashSet<TopicPartition>(assigned));
        await Assert.That(CanUseBufferedConsumeOneFastPath(consumer)).IsTrue();
    }

    [Test]
    public async Task AdaptiveProcessingDuration_StartsAtFirstMarkAndSurvivesLaterMarks()
    {
        var fetch = PendingFetchData.Create(Topic, Partition, [CreateBatch(0, CreateRecord(0, "a", "one"))]);
        try
        {
            await Assert.That(fetch.GetAdaptiveProcessingDuration()).IsEqualTo(TimeSpan.Zero);

            fetch.MarkAdaptiveProcessingStarted();
            Thread.Sleep(20);
            fetch.MarkAdaptiveProcessingStarted();

            // A second record's mark must not restart the fetch's processing time.
            await Assert.That(fetch.GetAdaptiveProcessingDuration()).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(15));
        }
        finally
        {
            fetch.Dispose();
        }
    }

    private static KafkaConsumer<TKey, TValue> CreateInitializedConsumer<TKey, TValue>(
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        PendingFetchData fetch)
    {
        var consumer = new KafkaConsumer<TKey, TValue>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                OffsetCommitMode = OffsetCommitMode.Manual,
                QueuedMinMessages = 1,
                FetchMaxWaitMs = 200
            },
            keyDeserializer,
            valueDeserializer);

        Type consumerType = typeof(KafkaConsumer<TKey, TValue>);
        consumerType.GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(consumer, true);
        consumer.Assign(fetch.TopicPartition);
        var fetchPositions = (System.Collections.Concurrent.ConcurrentDictionary<TopicPartition, long>)consumerType
            .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
        fetchPositions[fetch.TopicPartition] = 0;
        consumerType.GetMethod("EnqueuePendingFetch", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [fetch]);
        return consumer;
    }

    private static async Task<ConsumeResult<TKey, TValue>> ConsumeFirstAsync<TKey, TValue>(
        KafkaConsumer<TKey, TValue> consumer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<ConsumeResult<TKey, TValue>> records =
            consumer.ConsumeAsync(timeout.Token).GetAsyncEnumerator();
        if (!await records.MoveNextAsync())
        {
            throw new InvalidOperationException("The stream ended before the buffered record.");
        }

        return records.Current;
    }

    private static async Task<List<ConsumeResult<TKey, TValue>>> ConsumeFirstBatchAsync<TKey, TValue>(
        KafkaConsumer<TKey, TValue> consumer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<ConsumeBatch<TKey, TValue>> batches =
            consumer.ConsumeBatchAsync(timeout.Token).GetAsyncEnumerator();
        if (!await batches.MoveNextAsync())
        {
            throw new InvalidOperationException("The stream ended before the buffered batch.");
        }

        var results = new List<ConsumeResult<TKey, TValue>>();
        foreach (ConsumeResult<TKey, TValue> result in batches.Current)
        {
            results.Add(result);
        }

        return results;
    }

    private static void PublishActiveConsumedPosition(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        long position,
        int leaderEpoch)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "PublishActiveConsumedPositionCore",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("PublishActiveConsumedPositionCore method not found.");
        method.Invoke(consumer, [partition, position, leaderEpoch, 0L]);
    }

    private static bool CanUseBufferedConsumeOneFastPath(KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "CanUseBufferedConsumeOneFastPath",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CanUseBufferedConsumeOneFastPath method not found.");
        return (bool)method.Invoke(consumer, [CancellationToken.None])!;
    }

    private static byte[] Int32Bytes(int value)
    {
        byte[] bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Int64Bytes(long value)
    {
        byte[] bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }
}
