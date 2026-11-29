using System.Buffers.Binary;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

[Category("ConsumerGroup")]
public sealed class PartitionedKeyComparerIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task PublicHandlers_ByteArrayKeysUseContent(bool batches)
    {
        return VerifyOrderingAsync(Serializers.ByteArray, null, batches);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task PublicHandlers_RawMemoryKeysUseContent(bool batches)
    {
        return VerifyOrderingAsync(Serializers.RawBytes, null, batches);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task PublicHandlers_CustomReferenceKeysUseProvidedComparer(bool batches)
    {
        return VerifyOrderingAsync(new CustomerKeyDeserializer(), new CustomerKeyComparer(), batches);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task PublicHandlers_NullAndEmptyRawMemoryKeysStayDistinct(bool batches)
    {
        return VerifyOrderingAsync(Serializers.RawBytes, null, batches, nullAndEmpty: true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplacementInterceptors_PreserveNullAndEmptyRawMemoryKeys(bool singleRecord)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<byte[], string> producer = await Kafka.CreateProducer<byte[], string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await producer.ProduceAsync(topic, null, "null");
        await producer.ProduceAsync(topic, [], "empty");
        await using IKafkaConsumer<ReadOnlyMemory<byte>, string> consumer = await Kafka.CreateConsumer<ReadOnlyMemory<byte>, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithKeyDeserializer(Serializers.RawBytes)
            .WithValueDeserializer(Serializers.String)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(1)
            .AddInterceptor(new ReplacingValueInterceptor()).BuildAsync();
        consumer.Assign([new TopicPartition(topic, 0)]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeResult<ReadOnlyMemory<byte>, string>> records = consumer.ConsumeAsync(timeout.Token).GetAsyncEnumerator();
        for (int index = 0; index < 2; index++)
        {
            ConsumeResult<ReadOnlyMemory<byte>, string>? record;
            if (singleRecord)
            {
                record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(20), timeout.Token);
            }
            else
            {
                record = await records.MoveNextAsync() ? records.Current : null;
            }

            await Assert.That(record).IsNotNull();
            await Assert.That(record!.Value.Value).IsEqualTo("replaced");
            await Assert.That(record.Value.Key.IsEmpty).IsTrue();
            await Assert.That(record.Value.IsKeyNull).IsEqualTo(index == 0);
        }
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    [Arguments(true, 1)]
    [Arguments(false, 2)]
    [Arguments(true, 2)]
    [Arguments(false, 3)]
    [Arguments(true, 3)]
    public Task PublicHandlers_DeserializedNullStaysDistinctFromWireNull(bool batches, int keyKind)
    {
        return keyKind switch
        {
            0 => VerifyOrderingAsync(new NullKeyDeserializer<byte[]?>(), null, batches, nullAndEmpty: true),
            1 => VerifyOrderingAsync(new NullKeyDeserializer<string?>(), null, batches, nullAndEmpty: true),
            2 => VerifyOrderingAsync(new NullKeyDeserializer<int?>(), null, batches, nullAndEmpty: true),
            3 => VerifyOrderingAsync(new NullKeyDeserializer<string?>(), new NullRejectingComparer(), batches,
                nullAndEmpty: true),
            _ => throw new ArgumentOutOfRangeException(nameof(keyKind))
        };
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task AsyncConsumption_PreservesNullAndEmptyKeys(bool singleRecord, bool suspendDeserializer)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<byte[], string> producer = await Kafka.CreateProducer<byte[], string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await producer.ProduceAsync(topic, null, "null");
        await producer.ProduceAsync(topic, [], "empty");
        TaskCompletionSource started = NewSignal();
        TaskCompletionSource release = NewSignal();
        await using IKafkaConsumer<ReadOnlyMemory<byte>, string> consumer = await Kafka.CreateConsumer<ReadOnlyMemory<byte>, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithKeyDeserializer(new AsyncKeyDeserializer<ReadOnlyMemory<byte>>(Serializers.RawBytes,
                started, suspendDeserializer ? release.Task : Task.CompletedTask))
            .WithValueDeserializer(Serializers.String)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(1).BuildAsync();
        consumer.Assign([new TopicPartition(topic, 0)]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeResult<ReadOnlyMemory<byte>, string>> records = consumer.ConsumeAsync(timeout.Token).GetAsyncEnumerator();

        async ValueTask<ConsumeResult<ReadOnlyMemory<byte>, string>?> NextAsync()
        {
            if (singleRecord)
            {
                return await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(20), timeout.Token);
            }

            return await records.MoveNextAsync() ? records.Current : null;
        }

        ConsumeResult<ReadOnlyMemory<byte>, string>? nullKey = await NextAsync();
        await Assert.That(nullKey).IsNotNull();
        await Assert.That(nullKey!.Value.IsKeyNull).IsTrue();
        Task<ConsumeResult<ReadOnlyMemory<byte>, string>?> pending = NextAsync().AsTask();
        ConsumeResult<ReadOnlyMemory<byte>, string>? emptyKey;
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            if (suspendDeserializer)
            {
                await Assert.That(pending.IsCompleted).IsFalse();
            }
        }
        finally
        {
            release.TrySetResult();
            emptyKey = await pending;
        }

        await Assert.That(emptyKey).IsNotNull();
        await Assert.That(emptyKey!.Value.IsKeyNull).IsFalse();
        await Assert.That(nullKey.Value.Key.IsEmpty).IsTrue();
        await Assert.That(emptyKey.Value.Key.IsEmpty).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task PublicHandlers_CollisionTransitionKeepsExistingKeyOrdered(bool rawMemory)
    {
        return rawMemory ? VerifyCollisionTransitionAsync(Serializers.RawBytes)
            : VerifyCollisionTransitionAsync(Serializers.ByteArray);
    }

    private async Task VerifyCollisionTransitionAsync<TKey>(IDeserializer<TKey> deserializer)
    {
        const int RecordCount = 14;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<byte[], string> producer = await Kafka.CreateProducer<byte[], string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        for (int offset = 0; offset < RecordCount; offset++)
        {
            int identity = offset switch
            {
                11 => 0,
                12 => 2,
                _ => offset
            };
            byte[] key = new byte[1024];
            BinaryPrimitives.WriteInt32LittleEndian(key.AsSpan(identity is < 2 or 13 ? 1020 : 992), identity + 1);
            await producer.ProduceAsync(topic, key, "value");
        }

        TaskCompletionSource allKeysRead = NewSignal();
        await using IKafkaConsumer<TKey, string> consumer = await Kafka.CreateConsumer<TKey, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithKeyDeserializer(new CountingKeyDeserializer<TKey>(deserializer, RecordCount, allKeysRead))
            .WithValueDeserializer(Serializers.String)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(1).BuildAsync();
        consumer.Assign([new TopicPartition(topic, 0)]);
        TaskCompletionSource releaseFirst = NewSignal();
        TaskCompletionSource releaseSecond = NewSignal();
        TaskCompletionSource equalStarted = NewSignal();
        TaskCompletionSource sentinelStarted = NewSignal();
        TaskCompletionSource complete = NewSignal();
        int processed = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new PartitionedProcessingOptions
        {
            Ordering = PartitionedProcessingOrder.Key,
            MaxConcurrentHandlersPerPartition = 2,
            MaxHandlerBatchSize = 1,
            CommitPolicy = PartitionCommitPolicy.UserManaged
        };
        Task running = consumer.RunPartitionedAsync(async (_, record, cancellationToken) =>
        {
            switch (record.Offset)
            {
                case 0:
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                    break;
                case 1:
                    await releaseSecond.Task.WaitAsync(cancellationToken);
                    break;
                case 11:
                    equalStarted.TrySetResult();
                    break;
                case 13:
                    sentinelStarted.TrySetResult();
                    break;
            }

            if (Interlocked.Increment(ref processed) == RecordCount)
            {
                complete.TrySetResult();
            }
        }, options, timeout.Token).AsTask();
        try
        {
            // Both workers hold their lanes while all nine colliding keys enter
            // the coordinator. Release only the second worker to drain other keys.
            await allKeysRead.Task.WaitAsync(timeout.Token);
            releaseSecond.TrySetResult();
            await sentinelStarted.Task.WaitAsync(timeout.Token);
            await Assert.That(equalStarted.Task.IsCompleted).IsFalse();
            releaseFirst.TrySetResult();
            await complete.Task.WaitAsync(timeout.Token);
            await Assert.That(equalStarted.Task.IsCompleted).IsTrue();
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            await timeout.CancelAsync();
            try
            {
                await running;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
    }

    private sealed class CountingKeyDeserializer<TKey>(IDeserializer<TKey> inner, int expected, TaskCompletionSource complete)
        : IDeserializer<TKey>
    {
        private int _count;
        public TKey Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            TKey? key = inner.Deserialize(data, context);
            if (Interlocked.Increment(ref _count) == expected)
            {
                complete.TrySetResult();
            }

            return key;
        }
    }

    private async Task VerifyOrderingAsync<TKey>(
        IDeserializer<TKey> deserializer, IEqualityComparer<TKey>? comparer, bool batches,
        bool nullAndEmpty = false)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IKafkaProducer<byte[], string> producer = await Kafka.CreateProducer<byte[], string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync();
        await producer.ProduceAsync(topic, nullAndEmpty ? null : [1], "first");
        await producer.ProduceAsync(topic, nullAndEmpty ? null : [1], "equal");
        await producer.ProduceAsync(topic, nullAndEmpty ? [] : [2], "different");
        ConsumerBuilder<TKey, string> builder = Kafka.CreateConsumer<TKey, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithKeyDeserializer(deserializer)
            .WithValueDeserializer(Serializers.String)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(1);
        await using IKafkaConsumer<TKey, string> consumer = await builder.BuildAsync();
        consumer.Assign([new TopicPartition(topic, 0)]);
        TaskCompletionSource firstStarted = NewSignal();
        TaskCompletionSource releaseFirst = NewSignal();
        TaskCompletionSource equalStarted = NewSignal();
        TaskCompletionSource differentStarted = NewSignal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new PartitionedProcessingOptions
        {
            Ordering = PartitionedProcessingOrder.Key,
            MaxConcurrentHandlersPerPartition = 2,
            MaxHandlerBatchSize = 1,
            CommitPolicy = PartitionCommitPolicy.UserManaged
        };

        async ValueTask Handle(ConsumeResult<TKey, string> record, CancellationToken cancellationToken)
        {
            switch (record.Offset)
            {
                case 0:
                    firstStarted.TrySetResult();
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                    break;
                case 1:
                    equalStarted.TrySetResult();
                    break;
                case 2:
                    differentStarted.TrySetResult();
                    break;
            }
        }

        PartitionRecordProcessor<TKey, string> recordHandler = (_, record, token) => Handle(record, token);
        PartitionBatchProcessor<TKey, string> batchHandler = (_, records, token) => Handle(records[0], token);
        ValueTask processing = (batches, comparer) switch
        {
            (true, null) => consumer.RunPartitionedBatchesAsync(batchHandler, options, timeout.Token),
            (true, { } keyComparer) => consumer.RunPartitionedBatchesAsync(batchHandler, options, keyComparer, timeout.Token),
            (false, null) => consumer.RunPartitionedAsync(recordHandler, options, timeout.Token),
            (false, { } keyComparer) => consumer.RunPartitionedAsync(recordHandler, options, keyComparer, timeout.Token)
        };
        Task running = processing.AsTask();
        try
        {
            await firstStarted.Task.WaitAsync(timeout.Token);
            await differentStarted.Task.WaitAsync(timeout.Token);
            await Assert.That(equalStarted.Task.IsCompleted).IsFalse();
            releaseFirst.TrySetResult();
            await equalStarted.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await timeout.CancelAsync();
            try
            {
                await running;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                await Assert.That(running.IsCanceled).IsTrue();
            }
        }
    }

    private sealed class ReplacingValueInterceptor : IConsumerInterceptor<ReadOnlyMemory<byte>, string>
    {
        private static readonly byte[] s_replacement = "replaced"u8.ToArray();
        public ConsumeResult<ReadOnlyMemory<byte>, string> OnConsume(ConsumeResult<ReadOnlyMemory<byte>, string> result)
        {
            return new(result.Topic, result.Partition, result.Offset, result.Key, result.IsKeyNull,
                s_replacement, false, result.Headers, result.TimestampMs, result.TimestampType,
                result.LeaderEpoch, Serializers.RawBytes, Serializers.String, result.IsPartitionEof);
        }

        public void OnCommit(IReadOnlyList<TopicPartitionOffset> offsets)
        {
        }
    }

    private static TaskCompletionSource NewSignal()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class AsyncKeyDeserializer<TKey>(IDeserializer<TKey> deserializer,
        TaskCompletionSource started, Task release) : IAsyncDeserializer<TKey>
    {
        public async ValueTask<TKey> DeserializeAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return deserializer.Deserialize(data, context);
        }
    }

    private sealed class CustomerKey(byte id)
    {
        public byte Id
        {
            get;
        } = id;
    }

    private sealed class NullKeyDeserializer<TKey> : IDeserializer<TKey>
    {
        public TKey Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return default!;
        }
    }

    private sealed class NullRejectingComparer : IEqualityComparer<string?>
    {
        public bool Equals(string? x, string? y)
        {
            ArgumentNullException.ThrowIfNull(x);
            ArgumentNullException.ThrowIfNull(y);
            return StringComparer.Ordinal.Equals(x, y);
        }

        public int GetHashCode(string? obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            return StringComparer.Ordinal.GetHashCode(obj);
        }
    }

    private sealed class CustomerKeyDeserializer : IDeserializer<CustomerKey>
    {
        public CustomerKey Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return new(data.Span[0]);
        }
    }

    private sealed class CustomerKeyComparer : IEqualityComparer<CustomerKey>
    {
        public bool Equals(CustomerKey? x, CustomerKey? y)
        {
            return x!.Id == y!.Id;
        }
        public int GetHashCode(CustomerKey obj)
        {
            return obj.Id;
        }
    }
}
