using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

/// <summary>
/// End-to-end coverage for <see cref="IAsyncSerializer{T}"/>/<see cref="IAsyncDeserializer{T}"/>
/// (issue #2309): serdes that perform per-message asynchronous work, e.g. an encryption stack
/// fetching short-lived keys. The test serde XORs the payload with a "key" that is only obtainable
/// asynchronously, so a sync-only path would either fail or produce unreadable bytes.
/// </summary>
[Category("Serialization")]
public class AsyncSerdeTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const string HeldValue = "held";

    /// <summary>
    /// Simulates an IO-dependent envelope-encryption serde: every operation awaits an async "key
    /// fetch" before transforming the payload. Also counts invocations so tests can prove the
    /// async path (not a sync fallback) ran.
    /// </summary>
    private sealed class XorEncryptionStringSerde : IAsyncSerde<string>
    {
        private const byte Key = 0x5A;
        private int _serializeCalls;
        private int _deserializeCalls;

        public int SerializeCalls => Volatile.Read(ref _serializeCalls);
        public int DeserializeCalls => Volatile.Read(ref _deserializeCalls);

        private static async ValueTask<byte> FetchKeyAsync(CancellationToken cancellationToken)
        {
            // Force a real asynchronous hop, as a short-lived-key fetch would.
            await Task.Delay(1, cancellationToken);
            return Key;
        }

        public async ValueTask SerializeAsync(
            string value,
            IBufferWriter<byte> destination,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _serializeCalls);
            byte key = await FetchKeyAsync(cancellationToken);
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] ^= key;
            }

            destination.Write(bytes);
        }

        public async ValueTask<string> DeserializeAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _deserializeCalls);
            byte key = await FetchKeyAsync(cancellationToken);
            byte[] bytes = data.ToArray();
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] ^= key;
            }

            return Encoding.UTF8.GetString(bytes);
        }
    }

    private sealed class PreparingStringSerializer : ISerializer<string>, IAsyncSerializerPreparer<string>
    {
        private int _prepareCalls;
        private int _prepared;

        public int PrepareCalls => Volatile.Read(ref _prepareCalls);

        public async ValueTask PrepareAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _prepareCalls);
            Volatile.Write(ref _prepared, 1);
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            if (Volatile.Read(ref _prepared) == 0)
            {
                throw new InvalidOperationException("Serialize ran before asynchronous preparation.");
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    /// <summary>
    /// Keeps the preparation of every record for one topic pending until the test releases it. Every
    /// other topic is prepared synchronously. Also counts where the held records are serialized, so a
    /// test can prove they continued on another thread.
    /// </summary>
    private sealed class HeldTopicSerializer(string heldTopic) : ISerializer<string>, IAsyncSerializerPreparer<string>
    {
        private TaskCompletionSource? _hold;
        private int _heldOnThreadPool;

        public int HeldOnThreadPool => Volatile.Read(ref _heldOnThreadPool);

        public void Hold()
        {
            Volatile.Write(ref _hold, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        public void Release()
        {
            Interlocked.Exchange(ref _hold, null)?.SetResult();
        }

        public ValueTask PrepareAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return context.Topic == heldTopic && Volatile.Read(ref _hold) is { } hold
                ? new ValueTask(hold.Task)
                : default;
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            if (value == HeldValue && Thread.CurrentThread.IsThreadPoolThread)
            {
                Interlocked.Increment(ref _heldOnThreadPool);
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    [Test]
    public async Task AsyncSerde_ProduceAsyncAndConsumeAsync_RoundTrips()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        var producerSerde = new XorEncryptionStringSerde();
        var consumerSerde = new XorEncryptionStringSerde();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithKeySerializer(producerSerde)
            .WithValueSerializer(producerSerde)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(topic, "secret-key", "secret-value");
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
        await Assert.That(producerSerde.SerializeCalls).IsEqualTo(2);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(consumerSerde)
            .WithValueDeserializer(consumerSerde)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            await Assert.That(result.Key).IsEqualTo("secret-key");
            await Assert.That(result.Value).IsEqualTo("secret-value");
            break;
        }

        await Assert.That(consumerSerde.DeserializeCalls).IsEqualTo(2);
    }

    [Test]
    public async Task AsyncSerde_ConsumeOneAsync_RoundTrips()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(new XorEncryptionStringSerde())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(topic, "k1", "consume-one-value");

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(new XorEncryptionStringSerde())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        // Mixed configuration: key uses the built-in sync string deserializer, value the async serde.
        await Assert.That(result!.Value.Key).IsEqualTo("k1");
        await Assert.That(result.Value.Value).IsEqualTo("consume-one-value");
    }

    [Test]
    public async Task AsyncSerde_ProduceAllAsync_DeliversAllMessages()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";
        const int MessageCount = 50;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(new XorEncryptionStringSerde())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var messages = Enumerable.Range(0, MessageCount)
            .Select(i => new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            })
            .ToList();

        RecordMetadata[] results = await producer.ProduceAllAsync(messages);
        await Assert.That(results.Length).IsEqualTo(MessageCount);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(new XorEncryptionStringSerde())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        var seen = new HashSet<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token))
        {
            seen.Add(result.Value);
            if (seen.Count == MessageCount)
            {
                break;
            }
        }

        await Assert.That(seen.Count).IsEqualTo(MessageCount);
        for (int i = 0; i < MessageCount; i++)
        {
            await Assert.That(seen.Contains($"value-{i}")).IsTrue();
        }
    }

    [Test]
    public async Task AsyncSerde_FireAsync_DeliversMessage()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(new XorEncryptionStringSerde())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.FireAsync(topic, "fire-key", "fire-value");
        await producer.FlushAsync();

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(new XorEncryptionStringSerde())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("fire-value");
    }

    [Test]
    public async Task AsyncPreparer_FireAsync_PreparesAndDeliversMessage()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var serializer = new PreparingStringSerializer();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(serializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.FireAsync(topic, "fire-key", "prepared-value");
        await producer.FlushAsync();

        await Assert.That(serializer.PrepareCalls).IsEqualTo(1);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"test-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("prepared-value");
    }

    /// <summary>
    /// The producer caches the last topic's metadata per thread. A FireAsync call that continues on
    /// another thread must not write to the cache of the thread that started it: that thread can be
    /// producing to a topic with a different partition count, and a mixed-up cache sends its records
    /// to the wrong partition (PR #5299).
    /// </summary>
    /// <remarks>
    /// The mix-up needs two threads to write the same cache within a few instructions, which no public
    /// hook can force. Each round therefore overlaps the two writes, and the test repeats the round.
    /// It cannot fail by chance: correct routing does not depend on timing.
    /// </remarks>
    [Test]
    public async Task AsyncPreparer_FireAsync_ContinuesOnAnotherThread_KeepsKeysOnTheirPartitions()
    {
        const int Rounds = 20_000;
        string heldTopic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);
        string inlineTopic = await KafkaContainer.CreateTestTopicAsync(partitions: 12);
        string[] keys = [.. Enumerable.Range(0, 32).Select(i => $"key-{i}")];
        var serializer = new HeldTopicSerializer(heldTopic);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(serializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Learn where each key belongs while nothing is held and only one call runs at a time.
        int[] heldPartitions = await GetPartitionsAsync(heldTopic);
        int[] inlinePartitions = await GetPartitionsAsync(inlineTopic);
        await Assert.That(heldPartitions.Distinct().Count()).IsEqualTo(3);
        await Assert.That(inlinePartitions.Max()).IsGreaterThanOrEqualTo(3);

        var misrouted = new ConcurrentQueue<string>();
        var allDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Starts at 1 so that it cannot reach zero before the caller thread has sent everything.
        int outstanding = 1;

        // A dedicated thread, because the thread pool must run the held calls' continuations.
        var callerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new Thread(() =>
        {
            try
            {
                int inlineIndex = 0;
                for (int round = 0; round < Rounds; round++)
                {
                    serializer.Hold();
                    Task held = Fire(heldTopic, HeldValue, heldPartitions, round % keys.Length).AsTask();
                    serializer.Release();

                    do
                    {
                        Fire(inlineTopic, "inline", inlinePartitions, inlineIndex++ % keys.Length).AsTask().GetAwaiter().GetResult();
                    }
                    while (!held.IsCompleted);

                    held.GetAwaiter().GetResult();
                }

                callerDone.SetResult();
            }
            catch (Exception exception)
            {
                callerDone.SetException(exception);
            }
        })
        {
            IsBackground = true
        };
        caller.Start();

        await callerDone.Task.WaitAsync(TimeSpan.FromMinutes(2));
        CompleteOne();
        await producer.FlushAsync();
        await allDelivered.Task.WaitAsync(TimeSpan.FromMinutes(2));

        await Assert.That(serializer.HeldOnThreadPool).IsEqualTo(Rounds);
        await Assert.That(misrouted).IsEmpty();

        async Task<int[]> GetPartitionsAsync(string topic)
        {
            int[] partitions = new int[keys.Length];
            for (int i = 0; i < keys.Length; i++)
            {
                partitions[i] = (await producer.ProduceAsync(topic, keys[i], "expected")).Partition;
            }

            return partitions;
        }

        ValueTask Fire(string topic, string value, int[] partitions, int keyIndex)
        {
            Interlocked.Increment(ref outstanding);
            return producer.FireAsync(
                new ProducerMessage<string, string> { Topic = topic, Key = keys[keyIndex], Value = value },
                (metadata, error) =>
                {
                    if (error is not null || metadata.Partition != partitions[keyIndex])
                    {
                        misrouted.Enqueue(
                            $"{topic}/{keys[keyIndex]}: expected partition {partitions[keyIndex]}, " +
                            (error?.Message ?? $"got {metadata.Partition}"));
                    }

                    CompleteOne();
                });
        }

        void CompleteOne()
        {
            if (Interlocked.Decrement(ref outstanding) == 0)
            {
                allDelivered.SetResult();
            }
        }
    }

    [Test]
    public async Task AsyncSerde_MixedPreparer_ProduceAsync_PreparesAndDeliversMessage()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var keySerializer = new XorEncryptionStringSerde();
        var valueSerializer = new PreparingStringSerializer();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithKeySerializer(keySerializer)
            .WithValueSerializer(valueSerializer)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(topic, "mixed-key", "prepared-value");

        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
        await Assert.That(keySerializer.SerializeCalls).IsEqualTo(1);
        await Assert.That(valueSerializer.PrepareCalls).IsEqualTo(1);
    }

    [Test]
    public async Task AsyncSerde_FireAsyncWithDeliveryHandler_InvokesHandler()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(new XorEncryptionStringSerde())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        var delivered = new TaskCompletionSource<(RecordMetadata Metadata, Exception? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await producer.FireAsync(
            new ProducerMessage<string, string> { Topic = topic, Key = "k", Value = "handler-value" },
            (metadata, error) => delivered.TrySetResult((metadata, error)));
        await producer.FlushAsync();

        (RecordMetadata recordMetadata, Exception? exception) = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(exception).IsNull();
        await Assert.That(recordMetadata.Offset).IsGreaterThanOrEqualTo(0);
        await Assert.That(recordMetadata.Topic).IsEqualTo(topic);
    }

    [Test]
    public async Task AsyncSerde_NullValue_RoundTripsAsTombstone()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string?> producer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithValueSerializer(new XorEncryptionStringSerde()!)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(topic, "tombstone-key", null);

        await using IKafkaConsumer<string, string?> consumer = await Kafka.CreateConsumer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(new NullTolerantAsyncStringDeserializer())
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string?>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("tombstone-key");
        await Assert.That(result.Value.Value).IsNull();
    }

    private sealed class NullTolerantAsyncStringDeserializer : IAsyncDeserializer<string?>
    {
        public async ValueTask<string?> DeserializeAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return context.IsNull ? null : Encoding.UTF8.GetString(data.Span);
        }
    }
}
