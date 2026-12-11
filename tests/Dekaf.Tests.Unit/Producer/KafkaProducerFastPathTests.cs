using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

[NotInParallel("ActivityListener")]
public class KafkaProducerFastPathTests
{
    private const string Topic = "test-topic";
    private const int BufferMemoryLimit = 1024;

    [Test]
    public async Task TryProduceSyncCore_CustomPartitionerReentry_PreservesOuterKeyAndValue()
    {
        var partitioner = new ReentrantPartitioner();
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            CustomPartitioner = partitioner
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            new RecordHeaderStringSerializer());
        await StopProducerBackgroundLoopsAsync(producer);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        TopicInfo topicInfo = CreateTopicInfo();
        PooledValueTaskSource<RecordMetadata> innerCompletion = pool.Rent();
        PooledValueTaskSource<RecordMetadata> outerCompletion = pool.Rent();
        ValueTask<RecordMetadata> innerTask = innerCompletion.Task;
        ValueTask<RecordMetadata> outerTask = outerCompletion.Task;

        partitioner.OnFirstPartition = () =>
        {
            // Throws on failure; a successful return means the inner record was appended.
            InvokeTryProduceSyncCore(
                producer,
                new ProducerMessage<string, string> { Topic = Topic, Key = "inner", Value = "inner-value" },
                topicInfo,
                innerCompletion);
        };

        InvokeTryProduceSyncCore(
            producer,
            new ProducerMessage<string, string> { Topic = Topic, Key = "outer", Value = "outer-value" },
            topicInfo,
            outerCompletion);

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(2);
        await Assert.That(GetKeyString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner");
        await Assert.That(GetValueString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner-value");
        await Assert.That(GetHeaderValueString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner-value");
        await Assert.That(GetKeyString(readyBatch.RecordBatch.Records[1])).IsEqualTo("outer");
        await Assert.That(GetValueString(readyBatch.RecordBatch.Records[1])).IsEqualTo("outer-value");
        await Assert.That(GetHeaderValueString(readyBatch.RecordBatch.Records[1])).IsEqualTo("outer-value");

        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
        _ = await innerTask;
        _ = await outerTask;
    }

    [Test]
    public async Task FireAsync_RecordHeaderSerializerCustomPartitionerReentry_PreservesOuterKeyAndValue()
    {
        var partitioner = new ReentrantPartitioner();
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            CustomPartitioner = partitioner
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            new RecordHeaderStringSerializer());
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

        partitioner.OnFirstPartition = () =>
        {
            ValueTask innerProduce = producer.FireAsync(Topic, "inner", "inner-value");
            if (!innerProduce.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("Expected the reentrant hot path to complete synchronously.");
            }
        };

        await producer.FireAsync(Topic, "outer", "outer-value");

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(2);
        await Assert.That(GetKeyString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner");
        await Assert.That(GetValueString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner-value");
        await Assert.That(GetHeaderValueString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner-value");
        await Assert.That(GetKeyString(readyBatch.RecordBatch.Records[1])).IsEqualTo("outer");
        await Assert.That(GetValueString(readyBatch.RecordBatch.Records[1])).IsEqualTo("outer-value");
        await Assert.That(GetHeaderValueString(readyBatch.RecordBatch.Records[1])).IsEqualTo("outer-value");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task FireWithDeliveryHandler_KeepsTheTimestamp(bool useAsyncSerializer, bool useRecordHeaderSerializer)
    {
        // Microseconds where Kafka expects milliseconds: far after the year 9999, where DateTimeOffset ends.
        const long Micros = 1_796_684_000_259_000;
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using KafkaProducer<string, string> producer = useAsyncSerializer
            ? new KafkaProducer<string, string>(
                options, Serializers.String, Serializers.String, asyncValueSerializer: new AsyncStringSerializer())
            : new KafkaProducer<string, string>(
                options, Serializers.String, useRecordHeaderSerializer ? new RecordHeaderStringSerializer() : Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

        static void OnDelivery(RecordMetadata metadata, Exception? exception)
        {
        }

        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(5);
        await producer.FireWithTimestampMsAsync(Topic, "k", "v", headers: null, partition: 0, Micros, OnDelivery);
        await producer.FireAsync(Topic, "k", "v", headers: null, partition: 0, timestamp, OnDelivery);
        await producer.FireAsync(
            new ProducerMessage<string, string> { Topic = Topic, Key = "k", Value = "v", Partition = 0, Timestamp = timestamp },
            OnDelivery);

        Dekaf.Protocol.Records.RecordBatch batch =
            CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0)).RecordBatch;
        await Assert.That(batch.Records.Select(record => batch.GetRecordTimestamp(record.TimestampDelta)))
            .IsEquivalentTo([Micros, 5L, 5L], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(batch.MaxTimestamp).IsEqualTo(Micros);
    }

    [Test]
    public async Task FireAsync_CustomPartitionerWithEmptyCallerHeaders_AppendsStagedKeyHeader()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            CustomPartitioner = new BatchAwarePartitioner()
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            new RecordHeaderStringSerializer(),
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);
        var headers = new Headers();

        await producer.FireAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value",
            Headers = headers
        });

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(1);
        await Assert.That(GetNamedHeaderValueString(readyBatch.RecordBatch.Records[0], "identity"))
            .IsEqualTo("key");
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task FireAsync_KeyAndValueRecordHeaderSerializers_AppendBothStagedHeaders()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        var serializer = new ComponentRecordHeaderStringSerializer();
        await using var producer = new KafkaProducer<string, string>(options, serializer, serializer);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

        await producer.FireAsync(Topic, "key", "value");

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        Dekaf.Protocol.Records.Record record = readyBatch.RecordBatch.Records[0];
        await Assert.That(record.HeaderCount).IsEqualTo(2);
        await Assert.That(GetNamedHeaderValueString(record, "__key_schema_id")).IsEqualTo("key");
        await Assert.That(GetNamedHeaderValueString(record, "__value_schema_id")).IsEqualTo("value");
    }

    [Test]
    public async Task FireAsync_CustomPartitionerReusingCallerHeaders_PreservesOuterStagedHeaders()
    {
        const string Topic = "reentrant-caller-headers";
        int startedActivityCount = 0;
        string activityName = DekafDiagnostics.SendSpanName(Topic);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (activity.OperationName == activityName)
                {
                    startedActivityCount++;
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var unrelatedSource = new ActivitySource(DekafDiagnostics.ActivitySourceName);
        unrelatedSource.StartActivity("unrelated operation")?.Dispose();
        var partitioner = new ReentrantPartitioner();
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            CustomPartitioner = partitioner
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            new RecordHeaderStringSerializer(),
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer, topic: Topic);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);
        var headers = new Headers();
        int restoredHeaderCount = -1;
        string? restoredHeaderKey = null;

        partitioner.OnFirstPartition = () =>
        {
            ValueTask innerProduce = producer.FireAsync(new ProducerMessage<string, string>
            {
                Topic = Topic,
                Key = "inner",
                Value = "inner-value",
                Headers = headers
            });
            if (!innerProduce.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("Expected the reentrant hot path to complete synchronously.");
            }

            restoredHeaderCount = headers.Count;
            restoredHeaderKey = headers.Count > 0 ? headers[0].Key : null;
        };

        await producer.FireAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "outer",
            Value = "outer-value",
            Headers = headers
        });

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(startedActivityCount).IsEqualTo(2);
        await Assert.That(restoredHeaderCount).IsEqualTo(1);
        await Assert.That(restoredHeaderKey).IsEqualTo("traceparent");
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(2);
        await Assert.That(GetNamedHeaderValueString(readyBatch.RecordBatch.Records[0], "identity"))
            .IsEqualTo("inner");
        _ = GetNamedHeaderValueString(readyBatch.RecordBatch.Records[0], "traceparent");
        await Assert.That(GetNamedHeaderValueString(readyBatch.RecordBatch.Records[1], "identity"))
            .IsEqualTo("outer");
        _ = GetNamedHeaderValueString(readyBatch.RecordBatch.Records[1], "traceparent");
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task FireAsync_RecordHeaderSerializerNestedPartitionerReentry_PreservesEveryKeyAndValue()
    {
        var partitioner = new NestedReentrantPartitioner();
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            CustomPartitioner = partitioner
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            new RecordHeaderStringSerializer());
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

        partitioner.OnPartition = depth =>
        {
            ValueTask innerProduce = producer.FireAsync(Topic, $"inner-{depth}", $"inner-value-{depth}");
            if (!innerProduce.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("Expected the nested reentrant hot path to complete synchronously.");
            }
        };

        await producer.FireAsync(Topic, "outer", "outer-value");

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(3);
        await Assert.That(GetKeyString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner-2");
        await Assert.That(GetValueString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner-value-2");
        await Assert.That(GetHeaderValueString(readyBatch.RecordBatch.Records[0])).IsEqualTo("inner-value-2");
        await Assert.That(GetKeyString(readyBatch.RecordBatch.Records[1])).IsEqualTo("inner-1");
        await Assert.That(GetValueString(readyBatch.RecordBatch.Records[1])).IsEqualTo("inner-value-1");
        await Assert.That(GetHeaderValueString(readyBatch.RecordBatch.Records[1])).IsEqualTo("inner-value-1");
        await Assert.That(GetKeyString(readyBatch.RecordBatch.Records[2])).IsEqualTo("outer");
        await Assert.That(GetValueString(readyBatch.RecordBatch.Records[2])).IsEqualTo("outer-value");
        await Assert.That(GetHeaderValueString(readyBatch.RecordBatch.Records[2])).IsEqualTo("outer-value");
    }

    [Test]
    public async Task FireAsync_RecordHeaderBatchAwareCustomPartitioner_TracksPartitionCount()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            CustomPartitioner = new BatchAwarePartitioner()
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            new RecordHeaderStringSerializer());
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer, partitionCount: 3);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

        await producer.FireAsync(Topic, key: null, value: "value");

        int partitionCount = GetCurrentBatchPartitionCount(
            producer.RecordAccumulator,
            new TopicPartition(Topic, 0));
        await Assert.That(partitionCount).IsEqualTo(3);
    }

    [Test]
    public async Task ProduceAsync_TopicKeyValue_UsesHotPathWithCachedMetadata()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);

        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(Topic, "key", "value");

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(1);
        await Assert.That(GetKeyString(readyBatch.RecordBatch.Records[0])).IsEqualTo("key");
        await Assert.That(GetValueString(readyBatch.RecordBatch.Records[0])).IsEqualTo("value");

        readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
        RecordMetadata metadata = await produceTask;

        await Assert.That(metadata.Topic).IsEqualTo(Topic);
        await Assert.That(metadata.Partition).IsEqualTo(0);
        await Assert.That(metadata.Offset).IsEqualTo(7);
    }

    [Test]
    [Arguments(false, 16)]
    [Arguments(true, 16)]
    [Arguments(false, 2 * 1024 * 1024)]
    [Arguments(true, 2 * 1024 * 1024)]
    public async Task ByteArraySerdes_CopyCallerBytesOnceBeforeTheCallReturns(bool fireAndForget, int valueLength)
    {
        // The built-in byte[] serde hands the caller's array straight to the batch (issue #4913),
        // so the record must already hold its own copy when the produce call returns.
        await using KafkaProducer<byte[], byte[]> producer = await CreateSeededProducerAsync(
            Serializers.ByteArray, Serializers.ByteArray);
        byte[] key = [1, 2, 3];
        byte[] value = CreatePattern(valueLength);
        byte[] expectedValue = value.ToArray();

        ValueTask<RecordMetadata> produceTask = default;
        if (fireAndForget)
        {
            await producer.FireAsync(Topic, key, value);
        }
        else
        {
            produceTask = producer.ProduceAsync(Topic, key, value);
        }

        Array.Fill(key, (byte)0xFF);
        Array.Fill(value, (byte)0xFF);

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(1);
        Dekaf.Protocol.Records.Record record = readyBatch.RecordBatch.Records[0];
        await Assert.That(record.Key.ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(record.Value.Span.SequenceEqual(expectedValue)).IsTrue();

        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
        if (!fireAndForget)
        {
            _ = await produceTask;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RawBytesSerdes_CopyTheCallerSliceBeforeTheCallReturns(bool fireAndForget)
    {
        await using KafkaProducer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> producer =
            await CreateSeededProducerAsync(Serializers.RawBytes, Serializers.RawBytes);
        byte[] keyBuffer = [9, 8, 7, 6, 5];
        byte[] valueBuffer = CreatePattern(64);
        ReadOnlyMemory<byte> key = keyBuffer.AsMemory(1, 3);
        ReadOnlyMemory<byte> value = valueBuffer.AsMemory(8, 40);
        byte[] expectedValue = value.ToArray();

        ValueTask<RecordMetadata> produceTask = default;
        if (fireAndForget)
        {
            await producer.FireAsync(Topic, key, value);
        }
        else
        {
            produceTask = producer.ProduceAsync(Topic, key, value);
        }

        Array.Fill(keyBuffer, (byte)0xFF);
        Array.Fill(valueBuffer, (byte)0xFF);

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(1);
        Dekaf.Protocol.Records.Record record = readyBatch.RecordBatch.Records[0];
        await Assert.That(record.Key.ToArray()).IsEquivalentTo(new byte[] { 8, 7, 6 });
        await Assert.That(record.Value.Span.SequenceEqual(expectedValue)).IsTrue();

        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
        if (!fireAndForget)
        {
            _ = await produceTask;
        }
    }

    [Test]
    public async Task RawBytesSerdes_EmptyAndNullByteArrays_KeepTheirNullness()
    {
        await using KafkaProducer<byte[], ReadOnlyMemory<byte>> producer = await CreateSeededProducerAsync(
            Serializers.ByteArray, Serializers.RawBytes);

        await producer.FireAsync(Topic, null!, ReadOnlyMemory<byte>.Empty);
        await producer.FireAsync(Topic, [], default);

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(2);
        Dekaf.Protocol.Records.Record nullKey = readyBatch.RecordBatch.Records[0];
        Dekaf.Protocol.Records.Record emptyKey = readyBatch.RecordBatch.Records[1];
        await Assert.That(nullKey.IsKeyNull).IsTrue();
        await Assert.That(nullKey.IsValueNull).IsFalse();
        await Assert.That(nullKey.Value.Length).IsEqualTo(0);
        await Assert.That(emptyKey.IsKeyNull).IsFalse();
        await Assert.That(emptyKey.Key.Length).IsEqualTo(0);
        await Assert.That(emptyKey.IsValueNull).IsFalse();
        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
    }

    [Test]
    public async Task DirectBytesPath_IsSelectedOnlyForTheBuiltInPassThroughSerdes()
    {
        await using KafkaProducer<byte[], ReadOnlyMemory<byte>> builtIn = await CreateSeededProducerAsync(
            Serializers.ByteArray, Serializers.RawBytes);
        await using KafkaProducer<byte[], byte[]> custom = await CreateSeededProducerAsync(
            new PrefixingByteArraySerializer(), Serializers.ByteArray);

        await Assert.That(GetInstanceField<object>(builtIn, "_keyDirectBytes").ToString()).IsEqualTo("ByteArray");
        await Assert.That(GetInstanceField<object>(builtIn, "_valueDirectBytes").ToString()).IsEqualTo("RawBytes");
        await Assert.That(GetInstanceField<object>(custom, "_keyDirectBytes").ToString()).IsEqualTo("None");

        // A custom serializer for the same type still runs: its output, not the caller's array, is the key.
        await custom.FireAsync(Topic, [1, 2], [3]);
        ReadyBatch readyBatch = CompleteCurrentBatch(custom.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records[0].Key.ToArray()).IsEquivalentTo(new byte[] { 0xAB, 1, 2 });
        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
    }

    private sealed class PrefixingByteArraySerializer : ISerializer<byte[]>
    {
        public void Serialize<TWriter>(byte[] value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            Span<byte> span = destination.GetSpan(value.Length + 1);
            span[0] = 0xAB;
            value.CopyTo(span[1..]);
            destination.Advance(value.Length + 1);
        }
    }

    private static async Task<KafkaProducer<TKey, TValue>> CreateSeededProducerAsync<TKey, TValue>(
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            MaxRequestSize = 4 * 1024 * 1024,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        var producer = new KafkaProducer<TKey, TValue>(options, keySerializer, valueSerializer);
        await producer.StopSenderLoopsForTestingAsync();
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);
        return producer;
    }

    private static byte[] CreatePattern(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }

        return bytes;
    }

    [Test]
    public async Task ProduceAsync_CancelledAfterAppend_EarlierBatchAckDoesNotCompleteNextProduce()
    {
        // Issue #3716: the cancelled produce's completion source must not be re-rented while its
        // batch still holds it, or that batch's acknowledgement completes the next produce.
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            // Keep both records in their open batches until the test seals them.
            DeliveryLatencyTargetMs = 0
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        // Two partitions give each produce its own batch, so the first batch can be acknowledged
        // while the second produce's record is still unsent.
        SeedProducerMetadata(producer, partitionCount: 2);
        SetInstanceField(producer, "_initialized", true);

        using var cts = new CancellationTokenSource();
        ValueTask<RecordMetadata> cancelledProduce = producer.ProduceAsync(
            new ProducerMessage<string, string> { Topic = Topic, Key = "key-a", Value = "value-a", Partition = 0 },
            cts.Token);
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelledProduce);

        Task<RecordMetadata> nextProduce = producer.ProduceAsync(
            new ProducerMessage<string, string> { Topic = Topic, Key = "key-b", Value = "value-b", Partition = 1 })
            .AsTask();
        ReadyBatch firstBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        ReadyBatch secondBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 1));
        await Assert.That(GetKeyString(firstBatch.RecordBatch.Records[0])).IsEqualTo("key-a");
        await Assert.That(GetKeyString(secondBatch.RecordBatch.Records[0])).IsEqualTo("key-b");

        firstBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
        await Assert.That(nextProduce.IsCompleted).IsFalse();

        secondBatch.CompleteSend(baseOffset: 9, DateTimeOffset.UtcNow);

        RecordMetadata metadata = await nextProduce;
        await Assert.That(metadata.Partition).IsEqualTo(1);
        await Assert.That(metadata.Offset).IsEqualTo(9);
    }

    [Test]
    public async Task ProduceAsync_Tracing_RestoresCallerOwnedHeadersAfterAppend()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        Headers headers = new Headers(3).Add("existing", "value");

        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value",
            Headers = headers
        });

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("existing");

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
        _ = await produceTask;

        await Assert.That(headers.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_Tracing_DoesNotLeakSendSpanIntoCallerContext(bool withCallerSpan)
    {
        // TUnit's own listener keeps the Dekaf source live in parallel tests, so count only
        // this producer's spans. A ProduceAsync send span stops when delivery completes, before
        // the awaited ProduceAsync result is available.
        string clientId = $"test-producer-{Guid.NewGuid():N}";
        var sendSpans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is DekafDiagnostics.ActivitySourceName or "caller-test",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem(DekafDiagnostics.MessagingClientId), clientId))
                {
                    lock (sendSpans)
                    {
                        sendSpans.Add(activity);
                    }
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var callerSource = new ActivitySource("caller-test");
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = clientId,
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

        // Drop any ambient test-framework span so the no-caller case starts from a root context.
        Activity.Current = null;
        using Activity? callerSpan = withCallerSpan ? callerSource.StartActivity("caller") : null;
        var message = new ProducerMessage<string, string> { Topic = Topic, Key = "key", Value = "value" };

        // A long-lived loop: the sends are issued from one context without scoping it.
        ValueTask<RecordMetadata> first = producer.ProduceAsync(message);
        await Assert.That(Activity.Current).IsSameReferenceAs(callerSpan);
        ValueTask<RecordMetadata> second = producer.ProduceAsync(message);
        await Assert.That(Activity.Current).IsSameReferenceAs(callerSpan);

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
        _ = await first;
        _ = await second;

        await Assert.That(sendSpans.Count).IsEqualTo(2);
        await Assert.That(sendSpans[0].Parent).IsSameReferenceAs(callerSpan);
        await Assert.That(sendSpans[1].Parent).IsSameReferenceAs(callerSpan);
        await Assert.That(sendSpans[1].TraceId == sendSpans[0].TraceId).IsEqualTo(withCallerSpan);
        await Assert.That(sendSpans[0].GetTagItem("kafka.message.key")).IsEqualTo("key");
        // The two sends complete independently, so their spans can stop in either order.
        long[] offsets = [.. sendSpans.Select(span => (long)span.GetTagItem("kafka.offset")!).Order()];
        await Assert.That(offsets.SequenceEqual([0L, 1L])).IsTrue();
        // The messaging semconv types messaging.destination.partition.id as a string.
        await Assert.That(sendSpans[0].GetTagItem(DekafDiagnostics.MessagingDestinationPartitionId)).IsEqualTo("0");
        await Assert.That(sendSpans[0].GetTagItem("messaging.system.name")).IsEqualTo("kafka");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FireAsync_Tracing_SuccessfulSendSpanLeavesStatusUnset(bool useAsyncSerializer)
    {
        // Instrumentation leaves Ok to the application (OTel span-status guidance).
        string clientId = $"test-producer-{Guid.NewGuid():N}";
        var sendSpans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem(DekafDiagnostics.MessagingClientId), clientId))
                {
                    lock (sendSpans)
                    {
                        sendSpans.Add(activity);
                    }
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = clientId,
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };
        KafkaProducer<string, string> producer = useAsyncSerializer
            ? new KafkaProducer<string, string>(
                options,
                Serializers.String,
                Serializers.String,
                asyncValueSerializer: new AsyncStringSerializer())
            : new KafkaProducer<string, string>(
                options,
                Serializers.String,
                Serializers.String);
        await using (producer)
        {
            await StopProducerBackgroundLoopsAsync(producer);
            SeedProducerMetadata(producer);
            SetInstanceField(producer, "_initialized", true);
            AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

            await producer.FireAsync(new ProducerMessage<string, string> { Topic = Topic, Key = "key", Value = "value" });

            await Assert.That(sendSpans.Count).IsEqualTo(1);
            await Assert.That(sendSpans[0].Status).IsEqualTo(ActivityStatusCode.Unset);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ProduceAsync_Tracing_SendParentContext_OverridesCallerSpan(bool preserveTraceHeaders, bool useComponents)
    {
        // TUnit's own listener keeps the Dekaf source live in parallel tests, so count only
        // this producer's spans. A ProduceAsync send span stops when delivery completes, before
        // the awaited ProduceAsync result is available.
        string clientId = $"test-producer-{Guid.NewGuid():N}";
        var sendSpans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is DekafDiagnostics.ActivitySourceName or "caller-test",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem(DekafDiagnostics.MessagingClientId), clientId))
                {
                    lock (sendSpans)
                    {
                        sendSpans.Add(activity);
                    }
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var callerSource = new ActivitySource("caller-test");
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = clientId,
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

        using Activity? callerSpan = callerSource.StartActivity("caller");
        var stored = new ActivityContext(
            ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, isRemote: true);
        const string OriginalTraceparent = "00-1234567890abcdef1234567890abcdef-0123456789abcdef-01";
        var message = new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value",
            Headers = new Headers().Add("traceparent", OriginalTraceparent),
            PreserveTraceHeaders = preserveTraceHeaders
        };

        DekafDiagnostics.SendParentContext.Value = stored;
        ValueTask<RecordMetadata> produce;
        try
        {
            produce = useComponents
                ? producer.ProduceAsync(Topic, message.Key, message.Value, preserveTraceHeaders, message.Headers)
                : producer.ProduceAsync(message);
        }
        finally
        {
            DekafDiagnostics.SendParentContext.Value = default;
        }

        await Assert.That(Activity.Current).IsSameReferenceAs(callerSpan);
        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        Dekaf.Protocol.Records.Record record = readyBatch.RecordBatch.Records[0];
        int headerCount = record.HeaderCount;
        string traceparent = GetNamedHeaderValueString(record, "traceparent");
        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
        _ = await produce;

        await Assert.That(headerCount).IsEqualTo(1);
        await Assert.That(sendSpans.Count).IsEqualTo(1);
        await Assert.That(traceparent).IsEqualTo(preserveTraceHeaders ? OriginalTraceparent : sendSpans[0].Id);
        await Assert.That(sendSpans[0].TraceId).IsEqualTo(stored.TraceId);
        await Assert.That(sendSpans[0].ParentSpanId).IsEqualTo(stored.SpanId);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_SerializerFailure_RestoresCallerOwnedTraceHeaders(
        bool useAsyncSerializer)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-failing-serializer-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };
        KafkaProducer<string, string> producer = useAsyncSerializer
            ? new KafkaProducer<string, string>(
                options,
                Serializers.String,
                Serializers.String,
                asyncValueSerializer: ThrowingAsyncStringSerializer.Instance)
            : new KafkaProducer<string, string>(
                options,
                Serializers.String,
                ThrowingStringSerializer.Instance);
        await using (producer)
        {
            await StopProducerBackgroundLoopsAsync(producer);
            SeedProducerMetadata(producer);
            SetInstanceField(producer, "_initialized", true);
            Headers headers = new Headers(1).Add("existing", "value");

            _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = Topic,
                    Key = "key",
                    Value = "value",
                    Headers = headers
                }));

            await Assert.That(headers.Count).IsEqualTo(1);
            await Assert.That(headers[0].Key).IsEqualTo("existing");
        }
    }

    [Test]
    public async Task ProduceAsync_RecordHeaderSerializer_DoesNotMutateCallerHeaders()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-record-header-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            new RecordHeaderStringSerializer());
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        Headers headers = new Headers(1).Add("caller", "owned");

        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "identity-value",
            Headers = headers
        });

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("caller");
        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        Dekaf.Protocol.Records.Record record = readyBatch.RecordBatch.Records[0];
        await Assert.That(record.HeaderCount).IsEqualTo(3);
        await Assert.That(record.Headers![0].Key).IsEqualTo("caller");
        await Assert.That(record.Headers[1].Key).IsEqualTo("identity");
        await Assert.That(record.Headers[2].Key).IsEqualTo("traceparent");

        readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
        _ = await produceTask;
        await Assert.That(headers.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ProduceAsync_RecordHeaderSerializerCanRemoveCallerAndStagedHeaders()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-record-header-removal-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            new RemovingRecordHeaderStringSerializer());
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        Headers headers = new Headers()
            .Add("identity", "caller")
            .Add("caller", "owned");

        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value",
            Headers = headers
        });

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        Dekaf.Protocol.Records.Record record = readyBatch.RecordBatch.Records[0];
        string[] recordHeaderKeys = record.Headers![..record.HeaderCount]
            .Select(static header => header.Key)
            .ToArray();
        await Assert.That(recordHeaderKeys).DoesNotContain("identity");
        await Assert.That(recordHeaderKeys).Contains("caller");
        await Assert.That(recordHeaderKeys).Contains("retained");
        await Assert.That(headers.Select(static header => header.Key).ToArray())
            .IsEquivalentTo(["identity", "caller"]);

        readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
        _ = await produceTask;
    }

    [Test]
    public async Task FireAsync_ConcurrentRecordHeaderSerialization_SharingCallerHeaders_IsIsolated()
    {
        var serializer = new OverlappingRecordHeaderAsyncSerializer();
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-concurrent-record-header-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String,
            asyncValueSerializer: serializer);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);
        Headers headers = new Headers(1).Add("caller", "owned");

        Task first = producer.FireAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "first-key",
            Value = "first",
            Headers = headers
        }).AsTask();
        await serializer.FirstEntered;
        Task second = producer.FireAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "second-key",
            Value = "second",
            Headers = headers
        }).AsTask();

        await serializer.SecondAddedHeader;
        await first;
        serializer.ReleaseSecond();
        await second;

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(2);
        await Assert.That(GetNamedHeaderValueString(readyBatch.RecordBatch.Records[0], "identity"))
            .IsEqualTo("first");
        await Assert.That(GetNamedHeaderValueString(readyBatch.RecordBatch.Records[1], "identity"))
            .IsEqualTo("second");
        await Assert.That(headers[0].Key).IsEqualTo("caller");
        await Assert.That(headers.GetFirst("identity")).IsNull();
    }

    [Test]
    public async Task FireAsync_ConcurrentPreparedRecordHeaderSerialization_RentsOverflowWorkspace()
    {
        var serializer = new OverlappingPreparedRecordHeaderSerializer();
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-concurrent-prepared-header-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            serializer);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(producer.RecordAccumulator);

        Task first = producer.FireAsync(Topic, "first-key", "first").AsTask();
        Task second = producer.FireAsync(Topic, "second-key", "second").AsTask();
        serializer.ReleasePreparation();
        await Task.WhenAll(first, second);

        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(2);
        string[] identityValues = readyBatch.RecordBatch.Records
            .Select(static record => GetNamedHeaderValueString(record, "identity"))
            .ToArray();
        await Assert.That(identityValues).IsEquivalentTo(["first", "second"]);
    }

    [Test]
    public async Task ProduceAsync_PreparedRecordHeaderSerializerWithoutCallerHeaders_AppendsHeader()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-prepared-record-header-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        var serializer = new PreparedRecordHeaderStringSerializer();
        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            serializer);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);

        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(Topic, "key", "identity-value");
        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        Dekaf.Protocol.Records.Record record = readyBatch.RecordBatch.Records[0];

        await Assert.That(serializer.SerializePreparedCount).IsEqualTo(1);
        await Assert.That(GetNamedHeaderValueString(record, "identity")).IsEqualTo("identity-value");
        readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
        _ = await produceTask;
    }

    [Test]
    public async Task ProduceAsync_AsyncSerializerTracing_RestoresCallerOwnedHeadersAfterAppend()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String,
            asyncValueSerializer: new AsyncStringSerializer());
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        Headers headers = new Headers(3).Add("existing", "value");

        ValueTask<RecordMetadata> produceTask = producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value",
            Headers = headers
        });

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("existing");
        await Assert.That(() => producer.RecordAccumulator.BufferedBytes)
            .Eventually(bytes => bytes.IsGreaterThan(0), TimeSpan.FromSeconds(5));

        var topicPartition = new TopicPartition(Topic, 0);
        await Assert.That(() => HasCurrentOrSealedBatch(producer.RecordAccumulator, topicPartition))
            .Eventually(found => found.IsTrue(), TimeSpan.FromSeconds(5));
        // Publishing CurrentBatch precedes the worker's append. Completing it here
        // requires the same ownership fence as other asynchronous append tests.
        await TestWait.UntilAsync(
            () => GetSlowPathAppendCount(producer.RecordAccumulator, topicPartition) == 0,
            TimeSpan.FromSeconds(5));
        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, topicPartition);
        readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
        _ = await produceTask;

        await Assert.That(headers.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FireAsync_Tracing_AppendsTraceHeaderWithoutReplacingMessage()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);

        await using var producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "test-producer",
                BufferMemory = ulong.MaxValue,
                BatchSize = 4096,
                LingerMs = 10,
                RequestTimeoutMs = 500,
                DeliveryTimeoutMs = 1000,
                CloseTimeoutMs = 1000
            },
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        var message = new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value"
        };

        await producer.FireAsync(message);

        await Assert.That(message.Headers).IsNull();
        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        Dekaf.Protocol.Records.Record record = readyBatch.RecordBatch.Records[0];
        await Assert.That(record.HeaderCount).IsEqualTo(1);
        await Assert.That(record.Headers![0].Key).IsEqualTo("traceparent");
        readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
    }

    [Test]
    public async Task TransactionProduceAsync_CompletesContinuationInlineOnSenderThread()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-transaction-producer",
            TransactionalId = "test-transaction-id",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        producer._transactionState = TransactionState.Ready;
        ITransaction<string, string> transaction = producer.BeginTransaction();
        ValueTask<RecordMetadata> produceTask = transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value"
        });
        System.Runtime.CompilerServices.ValueTaskAwaiter<RecordMetadata> awaiter = produceTask.GetAwaiter();
        int continuationThreadId = 0;
        awaiter.UnsafeOnCompleted(() => continuationThreadId = Environment.CurrentManagedThreadId);
        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        int senderThreadId = Environment.CurrentManagedThreadId;

        readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);

        await Assert.That(continuationThreadId).IsEqualTo(senderThreadId);
        await Assert.That(awaiter.GetResult().Offset).IsEqualTo(7);
        producer._transactionState = TransactionState.Ready;
    }

    [Test]
    public async Task TransactionProduceAsync_InlineDisabled_BlockingContinuationDoesNotBlockCompleter()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-async-transaction-producer",
            TransactionalId = "test-transaction-id",
            InlineTransactionCompletions = false,
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        producer._transactionState = TransactionState.Ready;
        ITransaction<string, string> transaction = producer.BeginTransaction();
        ValueTask<RecordMetadata> produceTask = transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "value"
        });
        System.Runtime.CompilerServices.ValueTaskAwaiter<RecordMetadata> awaiter = produceTask.GetAwaiter();
        var continuationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseContinuation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        awaiter.UnsafeOnCompleted(() =>
        {
            continuationStarted.TrySetResult();
            releaseContinuation.Task.GetAwaiter().GetResult();
        });
        ReadyBatch readyBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));

        var completionTask = Task.Run(() => readyBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow));
        bool completionReturned;
        try
        {
            await continuationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            completionReturned = await Task.WhenAny(completionTask, Task.Delay(500)) == completionTask;
        }
        finally
        {
            releaseContinuation.TrySetResult();
        }

        await completionTask.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(completionReturned).IsTrue();
        await Assert.That(awaiter.GetResult().Offset).IsEqualTo(7);
        producer._transactionState = TransactionState.Ready;
    }

    [Test]
    public async Task TransactionProduceAsync_SequentialAwaitCanReenterProducerOnSenderThread()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-sequential-transaction-producer",
            TransactionalId = "test-transaction-id",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            // Background senders are stopped; direct batch completion does not produce acks.
            DeliveryLatencyTargetMs = 0
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        producer._transactionState = TransactionState.Ready;
        ITransaction<string, string> transaction = producer.BeginTransaction();
        ValueTask<long[]> produceTask = ProduceSequentiallyAsync(transaction);
        ReadyBatch firstBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));

        firstBatch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);

        ReadyBatch secondBatch = CompleteCurrentBatch(producer.RecordAccumulator, new TopicPartition(Topic, 0));
        secondBatch.CompleteSend(baseOffset: 8, DateTimeOffset.UtcNow);
        long[] offsets = await produceTask.ConfigureAwait(false);
        await Assert.That(offsets).IsEquivalentTo([7L, 8L]);
        producer._transactionState = TransactionState.Ready;

        static async ValueTask<long[]> ProduceSequentiallyAsync(ITransaction<string, string> transaction)
        {
            RecordMetadata first = await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = Topic,
                Key = "key-1",
                Value = "value-1"
            }).ConfigureAwait(false);
            RecordMetadata second = await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = Topic,
                Key = "key-2",
                Value = "value-2"
            }).ConfigureAwait(false);
            return [first.Offset, second.Offset];
        }
    }

    [Test]
    public async Task FireAsync_KeyedMessageOnStickyPartition_DoesNotAdvanceUniformStickyCounter()
    {
        const int PartitionCount = 3;
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1024,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000,
            // Background senders are stopped; this test buffers several batches without acks.
            DeliveryLatencyTargetMs = 0,
            EnableAdaptivePartitioning = false
        };

        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer, PartitionCount);
        SetInstanceField(producer, "_initialized", true);

        IPartitioner partitioner = GetInstanceField<IPartitioner>(producer, "_partitioner");
        int stickyPartition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, PartitionCount);
        string keyOnStickyPartition = FindKeyForPartition(partitioner, stickyPartition, PartitionCount);

        await producer.FireAsync(Topic, key: null, value: "sticky");
        long bufferedAfterStickyAppend = producer.RecordAccumulator.BufferedBytes;
        for (int i = 0; i < 6; i++)
        {
            await producer.FireAsync(Topic, keyOnStickyPartition, new string('v', 512));
        }

        await Assert.That(producer.RecordAccumulator.BufferedBytes)
            .IsGreaterThan(bufferedAfterStickyAppend + 1024);

        int partitionAfterKeyedAppends = partitioner.Partition(
            Topic,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            PartitionCount);

        await Assert.That(partitionAfterKeyedAppends).IsEqualTo(stickyPartition);
    }

    [Test]
    public async Task FireAsync_BufferMemoryExactlyFull_WaitsUntilSpaceIsReleased()
    {
        await using KafkaProducer<string, string> producer = await CreateBufferBoundaryProducerAsync(maxBlockMs: 30_000);
        RecordAccumulator accumulator = producer.RecordAccumulator;
        const string Key = "key";
        const string Value = "value";
        int recordSize = PartitionBatch.EstimateRecordSize(
            Encoding.UTF8.GetByteCount(Key),
            Encoding.UTF8.GetByteCount(Value),
            null,
            0);

        await Assert.That(accumulator.TryReserveMemoryForTest(BufferMemoryLimit)).IsTrue();
        int syntheticReservationRemaining = BufferMemoryLimit;

        try
        {
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(BufferMemoryLimit);
            await Assert.That(accumulator.TryReserveMemoryForTest(1)).IsFalse();

            long pressureBefore = accumulator.BufferPressureEvents;
            Task fireTask = producer.FireAsync(Topic, Key, Value).AsTask();

            await TestWait.UntilAsync(
                () => accumulator.BufferPressureEvents > pressureBefore,
                TimeSpan.FromSeconds(5));
            await Assert.That(fireTask.IsCompleted).IsFalse();

            accumulator.ReleaseMemory(recordSize);
            syntheticReservationRemaining -= recordSize;

            await fireTask.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(0);
        }
        finally
        {
            if (syntheticReservationRemaining > 0)
            {
                accumulator.ReleaseMemory(syntheticReservationRemaining);
            }
        }
    }

    [Test]
    public async Task FastPath_BufferFull_QueuesSlowPathAppendWithSameCompletion()
    {
        await using KafkaProducer<string, string> producer = await CreateBufferBoundaryProducerAsync(maxBlockMs: 30_000);
        RecordAccumulator accumulator = producer.RecordAccumulator;
        var topicPartition = new TopicPartition(Topic, 0);
        AccumulatorTestHelpers.KeepBatchesOpenDespiteAppLimitedBypass(accumulator);

        await Assert.That(accumulator.TryReserveMemoryForTest(BufferMemoryLimit)).IsTrue();
        int syntheticReservationRemaining = BufferMemoryLimit;

        try
        {
            bool usedFastPath = InvokeTryProduceSyncForAsync(
                producer,
                new ProducerMessage<string, string> { Topic = Topic, Key = "key", Value = "value" },
                runContinuationsAsynchronously: false,
                out PooledValueTaskSource<RecordMetadata>? completion);

            // Backpressure no longer bounces the caller onto the allocating async restart
            // path (issue #2444): the already-serialized record is handed to the slow-path
            // append worker and the caller keeps awaiting the same rented completion.
            await Assert.That(usedFastPath).IsTrue();
            await Assert.That(completion).IsNotNull();
            ValueTask<RecordMetadata> completionTask = completion!.Task;

            await TestWait.UntilAsync(
                () => accumulator.PendingAppendCountForTest == 1,
                TimeSpan.FromSeconds(5));
            await Assert.That(completionTask.IsCompleted).IsFalse();

            accumulator.ReleaseMemory(BufferMemoryLimit);
            syntheticReservationRemaining = 0;

            // The drainer temporarily removes active work from _pendingAppends, so queue
            // emptiness is not a completion fence. Worker ownership reaches zero only after
            // AppendAsync has committed the record.
            await TestWait.UntilAsync(
                () => GetSlowPathAppendCount(accumulator, topicPartition) == 0,
                TimeSpan.FromSeconds(5));
            await Assert.That(accumulator.PendingAppendCountForTest).IsEqualTo(0);

            ReadyBatch readyBatch = CompleteCurrentBatch(accumulator, topicPartition);
            await Assert.That(readyBatch.RecordBatch.Records.Count).IsEqualTo(1);
            readyBatch.CompleteSend(baseOffset: 3, DateTimeOffset.UtcNow);

            RecordMetadata metadata = await completionTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(metadata.Topic).IsEqualTo(Topic);
            await Assert.That(metadata.Offset).IsEqualTo(3);
        }
        finally
        {
            if (syntheticReservationRemaining > 0)
            {
                accumulator.ReleaseMemory(syntheticReservationRemaining);
            }
        }
    }

    [Test]
    public async Task FireAsync_BufferMemoryFull_MaxBlockExpiryThrowsKafkaTimeoutException()
    {
        const int MaxBlockMs = 100;
        await using KafkaProducer<string, string> producer = await CreateBufferBoundaryProducerAsync(MaxBlockMs);
        RecordAccumulator accumulator = producer.RecordAccumulator;

        await Assert.That(accumulator.TryReserveMemoryForTest(BufferMemoryLimit)).IsTrue();
        try
        {
            KafkaTimeoutException? exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
                await producer.FireAsync(Topic, "key", "value")
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(30)));

            await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.MaxBlock);
            await Assert.That(exception.Configured).IsEqualTo(TimeSpan.FromMilliseconds(MaxBlockMs));
        }
        finally
        {
            accumulator.ReleaseMemory(BufferMemoryLimit);
        }
    }

    [Test]
    public async Task FireAsync_WithCallback_BufferMemoryFull_DeliversMaxBlockTimeoutToCallback()
    {
        const int MaxBlockMs = 100;
        await using KafkaProducer<string, string> producer = await CreateBufferBoundaryProducerAsync(MaxBlockMs);
        RecordAccumulator accumulator = producer.RecordAccumulator;
        var callbackResult = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await Assert.That(accumulator.TryReserveMemoryForTest(BufferMemoryLimit)).IsTrue();
        try
        {
            Task fireTask = producer.FireAsync(
                new ProducerMessage<string, string>
                {
                    Topic = Topic,
                    Key = "key",
                    Value = "value"
                },
                (_, exception) => callbackResult.TrySetResult(exception)).AsTask();

            await fireTask.WaitAsync(TimeSpan.FromSeconds(30));
            Exception? exception = await callbackResult.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await Assert.That(exception).IsTypeOf<KafkaTimeoutException>();
            var timeout = (KafkaTimeoutException)exception!;
            await Assert.That(timeout.TimeoutKind).IsEqualTo(TimeoutKind.MaxBlock);
            await Assert.That(timeout.Configured).IsEqualTo(TimeSpan.FromMilliseconds(MaxBlockMs));
        }
        finally
        {
            accumulator.ReleaseMemory(BufferMemoryLimit);
        }
    }

    private static async Task<KafkaProducer<string, string>> CreateBufferBoundaryProducerAsync(int maxBlockMs)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "buffer-boundary-test",
            BufferMemory = BufferMemoryLimit,
            BatchSize = 4096,
            LingerMs = 10,
            MaxBlockMs = maxBlockMs,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String);
        await StopProducerBackgroundLoopsAsync(producer);
        SeedProducerMetadata(producer);
        SetInstanceField(producer, "_initialized", true);
        return producer;
    }

    private static TopicInfo CreateTopicInfo(int partitionCount = 1)
    {
        return new()
        {
            Name = Topic,
            Partitions = Enumerable.Range(0, partitionCount)
                .Select(partition => new PartitionInfo
                {
                    PartitionIndex = partition,
                    LeaderId = 0,
                    ReplicaNodes = [0],
                    IsrNodes = [0]
                })
                .ToArray()
        };
    }

    private static void SeedProducerMetadata<TKey, TValue>(
        KafkaProducer<TKey, TValue> producer,
        int partitionCount = 1,
        string topic = Topic)
    {
        MetadataManager metadataManager = GetInstanceField<MetadataManager>(producer, "_metadataManager");
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata
                {
                    NodeId = 0,
                    Host = "localhost",
                    Port = 9092
                }
            ],
            ClusterId = "test-cluster",
            ControllerId = 0,
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = topic,
                    Partitions = Enumerable.Range(0, partitionCount)
                        .Select(partition => new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = partition,
                            LeaderId = 0,
                            ReplicaNodes = [0],
                            IsrNodes = [0]
                        })
                        .ToArray()
                }
            ]
        });
    }

    private static string FindKeyForPartition(IPartitioner partitioner, int targetPartition, int partitionCount)
    {
        for (int i = 0; i < 10_000; i++)
        {
            string key = $"key-{i}";
            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            if (partitioner.Partition(Topic, keyBytes, keyIsNull: false, partitionCount) == targetPartition)
            {
                return key;
            }
        }

        throw new InvalidOperationException($"Could not find a key for partition {targetPartition}.");
    }

    private static void InvokeTryProduceSyncCore(
        KafkaProducer<string, string> producer,
        ProducerMessage<string, string> message,
        TopicInfo topicInfo,
        PooledValueTaskSource<RecordMetadata> completion)
    {
        MethodInfo? method = typeof(KafkaProducer<string, string>).GetMethod(
            "TryProduceSyncCore",
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [
                typeof(ProducerMessage<string, string>), typeof(TopicInfo), typeof(PooledValueTaskSource<RecordMetadata>),
                typeof(int), typeof(CancellationToken)
            ],
            modifiers: null);

        try
        {
            method!.Invoke(
                producer,
                [message, topicInfo, completion, RecordAccumulator.NoTransactionalGeneration, CancellationToken.None]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static bool InvokeTryProduceSyncForAsync(
        KafkaProducer<string, string> producer,
        ProducerMessage<string, string> message,
        bool runContinuationsAsynchronously,
        out PooledValueTaskSource<RecordMetadata>? completion)
    {
        MethodInfo? method = typeof(KafkaProducer<string, string>).GetMethod(
            "TryProduceSyncForAsync",
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [
                typeof(ProducerMessage<string, string>),
                typeof(Headers),
                typeof(bool),
                typeof(int),
                typeof(CancellationToken),
                typeof(PooledValueTaskSource<RecordMetadata>).MakeByRefType()
            ],
            modifiers: null);
        object?[] arguments =
        [
            message, message.Headers, runContinuationsAsynchronously,
            RecordAccumulator.NoTransactionalGeneration, CancellationToken.None, null
        ];

        try
        {
            bool result = (bool)method!.Invoke(producer, arguments)!;
            completion = (PooledValueTaskSource<RecordMetadata>?)arguments[5];
            return result;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static ReadyBatch CompleteCurrentBatch(RecordAccumulator accumulator, TopicPartition topicPartition)
    {
        object deques = GetInstanceField<object>(accumulator, "_partitionDeques");

        MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
        object[] parameters = new object[] { topicPartition, null! };
        bool found = (bool)tryGetValueMethod!.Invoke(deques, parameters)!;
        if (!found)
        {
            throw new InvalidOperationException("Partition deque was not found.");
        }

        object partitionDeque = parameters[1];
        object? partitionBatch = GetInstanceField<object?>(partitionDeque!, "CurrentBatch");
        if (partitionBatch is not null)
        {
            MethodInfo? completeMethod = partitionBatch.GetType().GetMethod("Complete");
            if (completeMethod!.Invoke(partitionBatch, null) is ReadyBatch completedBatch)
            {
                return completedBatch;
            }
        }

        MethodInfo? peekFirstMethod = partitionDeque.GetType().GetMethod("PeekFirst");
        if (peekFirstMethod!.Invoke(partitionDeque, null) is ReadyBatch readyBatch)
        {
            return readyBatch;
        }

        throw new InvalidOperationException("Partition deque did not contain a current or sealed batch.");
    }

    private static int GetCurrentBatchPartitionCount(
        RecordAccumulator accumulator,
        TopicPartition topicPartition)
    {
        object deques = GetInstanceField<object>(accumulator, "_partitionDeques");
        MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
        object[] parameters = new object[] { topicPartition, null! };
        if (!(bool)tryGetValueMethod!.Invoke(deques, parameters)!)
        {
            throw new InvalidOperationException("Partition deque was not found.");
        }

        object partitionBatch = GetInstanceField<object?>(parameters[1]!, "CurrentBatch")
            ?? throw new InvalidOperationException("Current batch was not found.");
        return (int)partitionBatch.GetType().GetProperty("PartitionCount")!.GetValue(partitionBatch)!;
    }

    private static bool HasCurrentOrSealedBatch(
        RecordAccumulator accumulator,
        TopicPartition topicPartition)
    {
        object deques = GetInstanceField<object>(accumulator, "_partitionDeques");
        MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
        object[] parameters = new object[] { topicPartition, null! };
        if (!(bool)tryGetValueMethod!.Invoke(deques, parameters)!)
        {
            return false;
        }

        object partitionDeque = parameters[1]!;
        if (GetInstanceField<object?>(partitionDeque, "CurrentBatch") is not null)
        {
            return true;
        }

        return partitionDeque.GetType().GetMethod("PeekFirst")!.Invoke(partitionDeque, null) is ReadyBatch;
    }

    private static int GetSlowPathAppendCount(
        RecordAccumulator accumulator,
        TopicPartition topicPartition)
    {
        object deques = GetInstanceField<object>(accumulator, "_partitionDeques");
        MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
        object[] parameters = new object[] { topicPartition, null! };
        if (!(bool)tryGetValueMethod!.Invoke(deques, parameters)!)
        {
            return 0;
        }

        object partitionDeque = parameters[1]!;
        return GetInstanceField<int>(partitionDeque, "SlowPathAppendCount");
    }

    private static ValueTask StopProducerBackgroundLoopsAsync(KafkaProducer<string, string> producer)
    {
        return producer.StopSenderLoopsForTestingAsync();
    }

    private static T GetInstanceField<T>(object target, string name)
    {
        const BindingFlags InstanceFieldFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo? field = target.GetType().GetField(name, InstanceFieldFlags);
        return (T)field!.GetValue(target)!;
    }

    private static void SetInstanceField<T>(object target, string name, T value)
    {
        const BindingFlags InstanceFieldFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo? field = target.GetType().GetField(name, InstanceFieldFlags);
        field!.SetValue(target, value);
    }

    private static string GetKeyString(Dekaf.Protocol.Records.Record record)
    {
        return Encoding.UTF8.GetString(record.Key.Span);
    }

    private static string GetValueString(Dekaf.Protocol.Records.Record record)
    {
        return Encoding.UTF8.GetString(record.Value.Span);
    }

    private static string GetHeaderValueString(Dekaf.Protocol.Records.Record record)
    {
        Header[]? headers = record.Headers;
        if (headers is null || record.HeaderCount != 1 || headers[0].Key != "identity")
        {
            string foundKey = headers is { Length: > 0 } ? headers[0].Key : "none";
            throw new InvalidOperationException(
                $"Expected one identity header; found {record.HeaderCount} ({foundKey}).");
        }

        return Encoding.UTF8.GetString(headers[0].Value.Span);
    }

    private static string GetNamedHeaderValueString(Dekaf.Protocol.Records.Record record, string key)
    {
        Header[]? headers = record.Headers;
        string? value = null;
        for (int index = 0; index < record.HeaderCount; index++)
        {
            if (headers![index].Key != key)
            {
                continue;
            }

            if (value is not null)
            {
                throw new InvalidOperationException($"Found duplicate '{key}' headers.");
            }

            value = Encoding.UTF8.GetString(headers[index].Value.Span);
        }

        return value ?? throw new InvalidOperationException($"Expected a '{key}' header.");
    }

    private sealed class RecordHeaderStringSerializer : ISerializer<string>, IRecordHeaderSerializer
    {
        public bool ProducesRecordHeaders => true;

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            context.Headers!.Add("identity", Encoding.UTF8.GetBytes(value));
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class ComponentRecordHeaderStringSerializer : ISerializer<string>, IRecordHeaderSerializer
    {
        public bool ProducesRecordHeaders => true;

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            string headerName = context.Component switch
            {
                SerializationComponent.Key => "__key_schema_id",
                SerializationComponent.Value => "__value_schema_id",
                _ => throw new ArgumentOutOfRangeException(nameof(context))
            };
            context.Headers!.Add(headerName, Encoding.UTF8.GetBytes(value));
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class RemovingRecordHeaderStringSerializer : ISerializer<string>, IRecordHeaderSerializer
    {
        public bool ProducesRecordHeaders => true;

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            context.Headers!.Add("identity", "staged");
            context.Headers.Remove("identity");
            context.Headers.Add("retained", "value");
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class PreparedRecordHeaderStringSerializer :
        ISerializer<string>,
        IAsyncSerializerPreparationAdmission<string>,
        IRecordHeaderSerializer
    {
        private static readonly object s_preparedSchema = new();

        public bool ProducesRecordHeaders => true;
        public int SerializePreparedCount
        {
            get; private set;
        }

        public ValueTask PrepareAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<SerializerPreparationAdmission> PrepareForSerializationAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return new(new SerializerPreparationAdmission("subject", 1, s_preparedSchema));
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            throw new InvalidOperationException("Prepared serialization admission was not used.");
        }

        public void SerializePrepared<TWriter>(
            string value,
            ref TWriter destination,
            SerializationContext context,
            in SerializerPreparationAdmission admission)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            SerializePreparedCount++;
            context.Headers!.Add("identity", Encoding.UTF8.GetBytes(value));
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class OverlappingPreparedRecordHeaderSerializer :
        ISerializer<string>,
        IAsyncSerializerPreparationAdmission<string>,
        IRecordHeaderSerializer
    {
        private static readonly object s_preparedSchema = new();
        private readonly TaskCompletionSource _preparation =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool ProducesRecordHeaders => true;

        internal void ReleasePreparation()
        {
            _preparation.TrySetResult();
        }

        public async ValueTask PrepareAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await _preparation.Task.WaitAsync(cancellationToken);
        }

        public async ValueTask<SerializerPreparationAdmission> PrepareForSerializationAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await _preparation.Task.WaitAsync(cancellationToken);
            return new SerializerPreparationAdmission("subject", 1, s_preparedSchema);
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            throw new InvalidOperationException("Prepared serialization admission was not used.");
        }

        public void SerializePrepared<TWriter>(
            string value,
            ref TWriter destination,
            SerializationContext context,
            in SerializerPreparationAdmission admission)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            context.Headers!.Add("identity", Encoding.UTF8.GetBytes(value));
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class AsyncStringSerializer : IAsyncSerializer<string>
    {
        public ValueTask SerializeAsync(
            string value,
            IBufferWriter<byte> destination,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            int byteCount = Encoding.UTF8.GetByteCount(value);
            Span<byte> span = destination.GetSpan(byteCount);
            int written = Encoding.UTF8.GetBytes(value, span);
            destination.Advance(written);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingStringSerializer : ISerializer<string>
    {
        internal static readonly ThrowingStringSerializer Instance = new();

        public void Serialize<TWriter>(
            string value,
            ref TWriter destination,
            SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            throw new InvalidOperationException("Serialization failed.");
        }
    }

    private sealed class ThrowingAsyncStringSerializer : IAsyncSerializer<string>
    {
        internal static readonly ThrowingAsyncStringSerializer Instance = new();

        public ValueTask SerializeAsync(
            string value,
            IBufferWriter<byte> destination,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromException(new InvalidOperationException("Serialization failed."));
        }
    }

    private sealed class OverlappingRecordHeaderAsyncSerializer : IAsyncSerializer<string>, IRecordHeaderSerializer
    {
        private readonly TaskCompletionSource _firstEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondAddedHeader =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseSecond =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _invocation;

        public bool ProducesRecordHeaders => true;
        internal Task FirstEntered => _firstEntered.Task;
        internal Task SecondAddedHeader => _secondAddedHeader.Task;

        internal void ReleaseSecond()
        {
            _releaseSecond.TrySetResult();
        }

        public async ValueTask SerializeAsync(
            string value,
            IBufferWriter<byte> destination,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _invocation) == 1)
            {
                _firstEntered.TrySetResult();
                await _secondAddedHeader.Task.WaitAsync(cancellationToken);
                context.Headers!.Add("identity", Encoding.UTF8.GetBytes(value));
            }
            else
            {
                context.Headers!.Add("identity", Encoding.UTF8.GetBytes(value));
                _secondAddedHeader.TrySetResult();
                await _releaseSecond.Task.WaitAsync(cancellationToken);
            }

            byte[] bytes = Encoding.UTF8.GetBytes(value);
            bytes.CopyTo(destination.GetSpan(bytes.Length));
            destination.Advance(bytes.Length);
        }
    }

    private sealed class ReentrantPartitioner : IPartitioner
    {
        private bool _hasReentered;

        public Action? OnFirstPartition
        {
            get; set;
        }

        public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
        {
            if (!_hasReentered)
            {
                _hasReentered = true;
                OnFirstPartition?.Invoke();
            }

            return 0;
        }
    }

    private sealed class NestedReentrantPartitioner : IPartitioner
    {
        private const int MaximumDepth = 2;
        private int _depth;

        public Action<int>? OnPartition
        {
            get; set;
        }

        public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
        {
            if (_depth == MaximumDepth)
            {
                return 0;
            }

            int depth = ++_depth;
            try
            {
                OnPartition?.Invoke(depth);
            }
            finally
            {
                _depth--;
            }

            return 0;
        }
    }

    private sealed class BatchAwarePartitioner : IPartitioner, IBatchCompletionAwarePartitioner
    {
        public int Partition(string topic, ReadOnlySpan<byte> key, bool keyIsNull, int partitionCount)
        {
            return 0;
        }

        public void OnBatchComplete(string topic, int partitionCount)
        {
        }
    }
}
