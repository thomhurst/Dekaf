using BenchmarkDotNet.Attributes;
using Dekaf.Consumer;
using Dekaf.Serialization;
using Dekaf.Testing;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser]
[ShortRunJob]
public class InMemoryConsumerBenchmarks
{
    private const string Topic = "in-memory-consumer";
    private const string MultiPartitionTopic = "in-memory-consumer-multi-partition";
    private const string GroupId = "benchmark-group";
    private const int SnapshotRecordCount = 256;
    private static readonly TopicPartitionOffset s_storedOffset = new(Topic, 0, 1);
    private static readonly IReadOnlyList<TopicPartitionOffset> s_explicitOffsets = [s_storedOffset];
    private InMemoryConsumer<Ignore, Ignore> _consumer = null!;
    private InMemoryConsumer<Ignore, Ignore> _manualCommitFaultConsumer = null!;
    private InMemoryConsumer<Ignore, Ignore> _unrelatedFaultConsumer = null!;
    private InMemoryConsumer<Ignore, Ignore> _asyncAutoCommitConsumer = null!;
    private InMemoryConsumer<Ignore, Ignore> _asyncAutoCommitUnrelatedFaultConsumer = null!;
    private InMemoryConsumer<Ignore, Ignore> _noStoreCommitFaultConsumer = null!;
    private InMemoryConsumer<Ignore, Ignore> _manualStoreNoFaultConsumer = null!;
    private InMemoryConsumer<Ignore, Ignore> _customPlanStoredOffsetConsumer = null!;
    private InMemoryConsumer<Ignore, Ignore> _snapshotConsumer = null!;
    private InMemoryConsumer<Ignore, Ignore>[] _multiPartitionCommitConsumers = null!;
    private Dictionary<TopicPartition, TopicPartitionOffset> _multiPartitionCommitOffsets = null!;
    private int _multiPartitionCommitConsumerIndex;
    private ConsumeResult<Ignore, Ignore>? _result;

    [GlobalSetup]
    public void Setup()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<Ignore, Ignore>(cluster);
        producer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        _consumer = new InMemoryConsumer<Ignore, Ignore>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoOffsetStore = false,
                OffsetCommitMode = OffsetCommitMode.Manual
            });
        _consumer.Subscribe(Topic);

        var manualCommitFaultCluster = new InMemoryKafkaCluster();
        var manualCommitFaultProducer = new InMemoryProducer<Ignore, Ignore>(manualCommitFaultCluster);
        manualCommitFaultProducer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        manualCommitFaultCluster.FaultPlan.FailPersistently(
            new KafkaFaultScope(KafkaFaultOperation.Commit, groupId: GroupId),
            new InvalidOperationException("commit-only"));
        _manualCommitFaultConsumer = new InMemoryConsumer<Ignore, Ignore>(
            manualCommitFaultCluster,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                OffsetCommitMode = OffsetCommitMode.Manual
            });
        _manualCommitFaultConsumer.Subscribe(Topic);

        var unrelatedFaultCluster = new InMemoryKafkaCluster();
        var unrelatedFaultProducer = new InMemoryProducer<Ignore, Ignore>(unrelatedFaultCluster);
        unrelatedFaultProducer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        unrelatedFaultCluster.FaultPlan.FailPersistently(
            new KafkaFaultScope(
                KafkaFaultOperation.Fetch,
                topic: "other-topic",
                partition: 0,
                groupId: GroupId),
            new InvalidOperationException("unrelated"));
        _unrelatedFaultConsumer = new InMemoryConsumer<Ignore, Ignore>(
            unrelatedFaultCluster,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoOffsetStore = false,
                OffsetCommitMode = OffsetCommitMode.Manual
            });
        _unrelatedFaultConsumer.Subscribe(Topic);

        _consumer.StoreOffset(s_storedOffset);
        _unrelatedFaultConsumer.StoreOffset(s_storedOffset);

        var asyncAutoCommitCluster = new InMemoryKafkaCluster();
        var asyncAutoCommitProducer = new InMemoryProducer<Ignore, Ignore>(asyncAutoCommitCluster);
        asyncAutoCommitProducer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        var completedDeserializer = new CompletedIgnoreDeserializer();
        _asyncAutoCommitConsumer = new InMemoryConsumer<Ignore, Ignore>(
            asyncAutoCommitCluster,
            completedDeserializer,
            completedDeserializer,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoOffsetStore = true,
                OffsetCommitMode = OffsetCommitMode.Auto,
                OffsetStoreTiming = OffsetStoreTiming.OnDelivery
            });
        _asyncAutoCommitConsumer.Subscribe(Topic);

        var asyncAutoCommitUnrelatedFaultCluster = new InMemoryKafkaCluster();
        var asyncAutoCommitUnrelatedFaultProducer =
            new InMemoryProducer<Ignore, Ignore>(asyncAutoCommitUnrelatedFaultCluster);
        asyncAutoCommitUnrelatedFaultProducer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        asyncAutoCommitUnrelatedFaultCluster.FaultPlan.FailPersistently(
            new KafkaFaultScope(
                KafkaFaultOperation.Commit,
                topic: "other-topic",
                partition: 0,
                groupId: GroupId),
            new InvalidOperationException("unrelated commit"));
        _asyncAutoCommitUnrelatedFaultConsumer = new InMemoryConsumer<Ignore, Ignore>(
            asyncAutoCommitUnrelatedFaultCluster,
            completedDeserializer,
            completedDeserializer,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoOffsetStore = true,
                OffsetCommitMode = OffsetCommitMode.Auto,
                OffsetStoreTiming = OffsetStoreTiming.OnDelivery
            });
        _asyncAutoCommitUnrelatedFaultConsumer.Subscribe(Topic);

        var noStoreCommitFaultCluster = new InMemoryKafkaCluster();
        var noStoreCommitFaultProducer = new InMemoryProducer<Ignore, Ignore>(noStoreCommitFaultCluster);
        noStoreCommitFaultProducer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        noStoreCommitFaultCluster.FaultPlan.FailPersistently(
            new KafkaFaultScope(KafkaFaultOperation.Commit, groupId: GroupId),
            new InvalidOperationException("commit-only"));
        _noStoreCommitFaultConsumer = new InMemoryConsumer<Ignore, Ignore>(
            noStoreCommitFaultCluster,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoOffsetStore = false,
                OffsetCommitMode = OffsetCommitMode.Auto
            });
        _noStoreCommitFaultConsumer.Subscribe(Topic);

        var manualStoreNoFaultCluster = new InMemoryKafkaCluster();
        var manualStoreNoFaultProducer = new InMemoryProducer<Ignore, Ignore>(manualStoreNoFaultCluster);
        manualStoreNoFaultProducer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        _manualStoreNoFaultConsumer = new InMemoryConsumer<Ignore, Ignore>(
            manualStoreNoFaultCluster,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoOffsetStore = false,
                OffsetCommitMode = OffsetCommitMode.Auto
            });
        _manualStoreNoFaultConsumer.Subscribe(Topic);
        for (int partition = 1; partition <= 1024; partition++)
        {
            _manualStoreNoFaultConsumer.StoreOffset(
                new TopicPartitionOffset("other-topic", partition, 1));
        }

        var customInnerPlan = new KafkaFaultPlan();
        var customPlanCluster = new InMemoryKafkaCluster(
            new InMemoryKafkaClusterOptions(),
            new DelegatingFaultPlan(customInnerPlan));
        var customPlanProducer = new InMemoryProducer<Ignore, Ignore>(customPlanCluster);
        customPlanProducer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        customInnerPlan.FailPersistently(
            new KafkaFaultScope(
                KafkaFaultOperation.Commit,
                topic: "other-topic",
                partition: 0,
                groupId: GroupId),
            new InvalidOperationException("unrelated commit"));
        _customPlanStoredOffsetConsumer = new InMemoryConsumer<Ignore, Ignore>(
            customPlanCluster,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoOffsetStore = false,
                OffsetCommitMode = OffsetCommitMode.Auto
            });
        _customPlanStoredOffsetConsumer.Subscribe(Topic);
        for (int partition = 1; partition <= 1024; partition++)
        {
            _customPlanStoredOffsetConsumer.StoreOffset(
                new TopicPartitionOffset("other-topic", partition, 1));
        }

        _customPlanStoredOffsetConsumer.StoreOffset(s_storedOffset);

        var snapshotCluster = new InMemoryKafkaCluster();
        var snapshotProducer = new InMemoryProducer<Ignore, Ignore>(snapshotCluster);
        for (int i = 0; i < SnapshotRecordCount; i++)
        {
            snapshotProducer.ProduceAsync(Topic, default, default).GetAwaiter().GetResult();
        }

        _snapshotConsumer = new InMemoryConsumer<Ignore, Ignore>(
            snapshotCluster,
            new InMemoryConsumerOptions
            {
                GroupId = GroupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoOffsetStore = false,
                OffsetCommitMode = OffsetCommitMode.Manual
            });
        _snapshotConsumer.Subscribe(Topic);

        SetupMultiPartitionCommitConsumers();
    }

    private void SetupMultiPartitionCommitConsumers()
    {
        var multiPartitionCluster = new InMemoryKafkaCluster();
        multiPartitionCluster.CreateTopic(MultiPartitionTopic, partitionCount: 8);
        var assignment = new TopicPartition[8];
        var offsets = new TopicPartitionOffset[8];
        var firstFourOffsets = new Dictionary<TopicPartition, TopicPartitionOffset>();
        _multiPartitionCommitOffsets = [];
        for (int partition = 0; partition < assignment.Length; partition++)
        {
            var topicPartition = new TopicPartition(MultiPartitionTopic, partition);
            var offset = new TopicPartitionOffset(MultiPartitionTopic, partition, 1);
            assignment[partition] = topicPartition;
            offsets[partition] = offset;
            _multiPartitionCommitOffsets.Add(topicPartition, offset);
            if (partition < 4)
            {
                firstFourOffsets.Add(topicPartition, offset);
            }
        }

        // One fresh consumer per invocation, for every stage of the run. BenchmarkDotNet 0.16
        // runs up to six tiering (jitting) iterations before warmup, so 16 invocations over
        // jitting, warmup and measurement need far more than 128 consumers.
        _multiPartitionCommitConsumers = new InMemoryConsumer<Ignore, Ignore>[1024];
        for (int consumerIndex = 0; consumerIndex < _multiPartitionCommitConsumers.Length; consumerIndex++)
        {
            string groupId = $"{GroupId}-{consumerIndex}";
            multiPartitionCluster.CommitOffsets(groupId, offsets);
            var consumer = new InMemoryConsumer<Ignore, Ignore>(
                multiPartitionCluster,
                new InMemoryConsumerOptions
                {
                    GroupId = groupId,
                    AutoOffsetReset = AutoOffsetReset.Earliest,
                    EnableAutoOffsetStore = false,
                    OffsetCommitMode = OffsetCommitMode.Manual
                });
            consumer.Assign(assignment);
            consumer.CommitOffsetsFrom(firstFourOffsets);

            _multiPartitionCommitConsumers[consumerIndex] = consumer;
        }
    }

    [Benchmark]
    [InvocationCount(131072)]
    public void ConsumeOneNoFault()
    {
        _consumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        ValueTask<ConsumeResult<Ignore, Ignore>?> operation = _consumer.ConsumeOneAsync(TimeSpan.Zero);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("No-fault consume did not complete synchronously.");
        }

        _result = operation.Result;
    }

    [Benchmark]
    [InvocationCount(131072)]
    public void ConsumeOneUnrelatedFault()
    {
        _unrelatedFaultConsumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        ValueTask<ConsumeResult<Ignore, Ignore>?> operation = _unrelatedFaultConsumer.ConsumeOneAsync(TimeSpan.Zero);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Unrelated-fault consume did not complete synchronously.");
        }

        _result = operation.Result;
    }

    [Benchmark]
    [InvocationCount(262144)]
    public void ConsumeOneManualCommitFault()
    {
        _manualCommitFaultConsumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        ValueTask<ConsumeResult<Ignore, Ignore>?> operation = _manualCommitFaultConsumer.ConsumeOneAsync(TimeSpan.Zero);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Manual commit fault consume did not complete synchronously.");
        }

        _result = operation.Result;
    }

    [Benchmark]
    [InvocationCount(131072)]
    public void ConsumeOneAsyncAutoCommitNoFault()
    {
        _asyncAutoCommitConsumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        ValueTask<ConsumeResult<Ignore, Ignore>?> operation = _asyncAutoCommitConsumer.ConsumeOneAsync(TimeSpan.Zero);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Async auto-commit consume did not complete synchronously.");
        }

        _result = operation.Result;
    }

    [Benchmark]
    [InvocationCount(16)]
    public void CommitStoredOffsetsEightPartitions()
    {
        _multiPartitionCommitConsumers[_multiPartitionCommitConsumerIndex++]
            .CommitOffsetsFrom(_multiPartitionCommitOffsets);
    }

    [Benchmark]
    [InvocationCount(131072)]
    public void ConsumeOneAsyncAutoCommitUnrelatedFault()
    {
        _asyncAutoCommitUnrelatedFaultConsumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        ValueTask<ConsumeResult<Ignore, Ignore>?> operation = _asyncAutoCommitUnrelatedFaultConsumer.ConsumeOneAsync(TimeSpan.Zero);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Async auto-commit unrelated-fault consume did not complete synchronously.");
        }

        _result = operation.Result;
    }

    [Benchmark]
    [InvocationCount(131072)]
    public void ConsumeOneAutoCommitNoStoredOffset()
    {
        _noStoreCommitFaultConsumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        ValueTask<ConsumeResult<Ignore, Ignore>?> operation = _noStoreCommitFaultConsumer.ConsumeOneAsync(TimeSpan.Zero);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("No-stored-offset consume did not complete synchronously.");
        }

        _result = operation.Result;
    }

    [Benchmark]
    [InvocationCount(131072)]
    public void ConsumeOneAutoCommitManualStoreNoFault()
    {
        _manualStoreNoFaultConsumer.StoreOffset(s_storedOffset);
        _manualStoreNoFaultConsumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        ValueTask<ConsumeResult<Ignore, Ignore>?> operation = _manualStoreNoFaultConsumer.ConsumeOneAsync(TimeSpan.Zero);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Manual-store no-fault consume did not complete synchronously.");
        }

        _result = operation.Result;
    }

    [Benchmark]
    [InvocationCount(131072)]
    public void ConsumeOneCustomPlanStoredOffset()
    {
        _customPlanStoredOffsetConsumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        ValueTask<ConsumeResult<Ignore, Ignore>?> operation = _customPlanStoredOffsetConsumer.ConsumeOneAsync(TimeSpan.Zero);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Custom-plan consume did not complete synchronously.");
        }

        _result = operation.Result;
    }

    [Benchmark]
    public async Task<int> ConsumeSnapshotNoFault()
    {
        _snapshotConsumer.Seek(new TopicPartitionOffset(Topic, 0, 0));
        int count = 0;
        await foreach (ConsumeResult<Ignore, Ignore> result in _snapshotConsumer.ConsumeSnapshotAsync().ConfigureAwait(false))
        {
            _result = result;
            count++;
        }

        if (count != SnapshotRecordCount)
        {
            throw new InvalidOperationException("Snapshot benchmark consumed an unexpected record count.");
        }

        return count;
    }

    [Benchmark]
    [InvocationCount(4194304)]
    public void StoreOffsetNoFault()
    {
        _consumer.StoreOffset(s_storedOffset);
    }

    [Benchmark]
    [InvocationCount(4194304)]
    public void StoreOffsetUnrelatedFault()
    {
        _unrelatedFaultConsumer.StoreOffset(s_storedOffset);
    }

    [Benchmark]
    [InvocationCount(131072)]
    public void CommitExplicitNoFault()
    {
        ValueTask operation = _consumer.CommitAsync(s_explicitOffsets);
        if (!operation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("No-fault commit did not complete synchronously.");
        }

        operation.GetAwaiter().GetResult();
    }

    private sealed class CompletedIgnoreDeserializer : IAsyncDeserializer<Ignore>, IInputIsolatedDeserializer
    {
        public ValueTask<Ignore> DeserializeAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(default(Ignore));
        }
    }

    private sealed class DelegatingFaultPlan(KafkaFaultPlan inner) : IKafkaFaultPlan
    {
        public event Action<KafkaFaultObservation>? FaultConsumed
        {
            add
            {
                inner.FaultConsumed += value;
            }
            remove
            {
                inner.FaultConsumed -= value;
            }
        }

        public int Count => inner.Count;

        public long Version => inner.Version;

        public bool HasMatchingFault(in KafkaFaultScope operationScope)
        {
            return inner.HasMatchingFault(operationScope);
        }

        public bool HasPotentialFault(
            KafkaFaultOperation operation,
            string? groupId,
            IReadOnlySet<TopicPartition> resources)
        {
            return inner.HasPotentialFault(operation, groupId, resources);
        }

        public bool TryGetFirstMatchingFaultScope(
            ReadOnlySpan<KafkaFaultScope> operationScopes,
            out KafkaFaultScope operationScope)
        {
            return inner.TryGetFirstMatchingFaultScope(operationScopes, out operationScope);
        }

        public bool TryApplyFirstMatchingFault(
            ReadOnlySpan<KafkaFaultScope> operationScopes,
            out ValueTask application,
            CancellationToken cancellationToken = default)
        {
            return inner.TryApplyFirstMatchingFault(operationScopes, out application, cancellationToken);
        }

        public void Fail(KafkaFaultScope scope, Exception exception, int occurrenceCount = 1)
        {
            inner.Fail(scope, exception, occurrenceCount);
        }

        public void FailPersistently(KafkaFaultScope scope, Exception exception)
        {
            inner.FailPersistently(scope, exception);
        }

        public KafkaFaultBarrier PauseNext(KafkaFaultScope scope)
        {
            return inner.PauseNext(scope);
        }

        public ValueTask ApplyAsync(
            KafkaFaultScope operationScope,
            CancellationToken cancellationToken = default)
        {
            return inner.ApplyAsync(operationScope, cancellationToken);
        }

        public int Clear(KafkaFaultScope scope)
        {
            return inner.Clear(scope);
        }

        public int Clear()
        {
            return inner.Clear();
        }
    }
}
