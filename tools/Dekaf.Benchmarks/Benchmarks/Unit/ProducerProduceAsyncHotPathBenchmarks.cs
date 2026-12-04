using System.Reflection;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Broker-free benchmark for the awaited <see cref="KafkaProducer{TKey,TValue}.ProduceAsync(ProducerMessage{TKey,TValue},CancellationToken)"/>
/// synchronous fast path: admission, metadata cache, serialization, partitioning and the span
/// append into the accumulator with a completion source. After each round of produces the
/// benchmark thread seals the expired batches and completes and recycles them (as a sender would
/// on success), so each produce's pooled completion resolves and is returned; nothing is set up
/// per iteration. Completion runs on the benchmark thread: a separate drainer thread made the
/// timed region measure the cross-thread handoff and thread scheduling, which drifted beyond the
/// gate tolerance between runs of identical code (#3864). <see cref="Transactional"/> adds the
/// transactional admission check (a producer with a TransactionalId in an open transaction).
/// Uses only APIs that exist on main so the gate compares both revisions.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 5)]
public class ProducerProduceAsyncHotPathBenchmarks
{
    private const string Topic = "producer-produce-hot-path";
    private const int ProducesPerInvoke = 100;
    private const long FixtureCapacityBytes = 1L << 30;
    private static readonly string[] s_keys = BenchmarkData.CreateKeys(ProducesPerInvoke);

    private readonly ValueTask<RecordMetadata>[] _pending = new ValueTask<RecordMetadata>[ProducesPerInvoke];
    private KafkaProducer<string, string> _producer = null!;
    private KafkaClient? _client;
    private RecordAccumulator _accumulator = null!;
    private ProducerMessage<string, string>[] _messages = null!;

    [Params(1, 12)]
    public int PartitionCount
    {
        get; set;
    }

    [Params(1, 2)]
    public int TopicCount
    {
        get; set;
    }

    [Params(false, true)]
    public bool Transactional
    {
        get; set;
    }

    [Params(false, true)]
    public bool SharedClient
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "producer-produce-hot-path",
            BufferMemory = (ulong)FixtureCapacityBytes,
            BatchSize = 1_048_576,
            LingerMs = 0,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1_000,
            CloseTimeoutMs = 1_000,
            EnableIdempotence = false,
            DeliveryLatencyTargetMs = 0,
            UnackedByteBudgetCapOverride = FixtureCapacityBytes,
            TransactionalId = Transactional ? "producer-produce-hot-path" : null,
        };
        if (SharedClient)
        {
            _client = Kafka.Connect(options.BootstrapServers[0]);
            KafkaClientInfrastructure shared = GetInstanceField<KafkaClientInfrastructure>(_client, "_infrastructure");
            _producer = new KafkaProducer<string, string>(options, Serializers.String, Serializers.String,
                shared.ConnectionPool, shared.MetadataManager, shared.MemoryBudget);
        }
        else
        {
            _producer = new KafkaProducer<string, string>(options, Serializers.String, Serializers.String);
        }

        await _producer.StopSenderLoopsForTestingAsync().ConfigureAwait(false);
        string[] topics = Enumerable.Range(0, TopicCount).Select(i => $"{Topic}-{i}").ToArray();
        SeedMetadata(_producer, PartitionCount, topics);
        if (Transactional)
        {
            _producer._transactionState = TransactionState.InTransaction;
        }

        _accumulator = _producer.RecordAccumulator;

        string value = new string('x', 100);
        _messages = new ProducerMessage<string, string>[ProducesPerInvoke];
        for (int i = 0; i < _messages.Length; i++)
        {
            _messages[i] = new ProducerMessage<string, string>
            {
                Topic = topics[i % topics.Length],
                Key = s_keys[i],
                Value = value
            };
        }

        for (int i = 0; i < 20; i++)
        {
            ProduceBatch();
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _producer.DisposeAsync().ConfigureAwait(false);
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Benchmark(OperationsPerInvoke = ProducesPerInvoke)]
    public void ProduceBatch()
    {
        for (int i = 0; i < ProducesPerInvoke; i++)
        {
            _pending[i] = _producer.ProduceAsync(_messages[i]);
        }

        // Seal and complete the batches on this thread; no continuation is registered, so
        // completing the pooled sources schedules nothing. GetResult returns each source to its
        // pool. The loop normally finishes in one pass: LingerMs = 0 seals every open batch.
        for (int i = 0; i < ProducesPerInvoke; i++)
        {
            ValueTask<RecordMetadata> pending = _pending[i];
            while (!pending.IsCompleted)
            {
                CompletePublishedBatches(_accumulator);
            }

            pending.GetAwaiter().GetResult();
            _pending[i] = default;
        }
    }

    internal static void CompletePublishedBatches(RecordAccumulator accumulator)
    {
        // The linger loop is stopped with the senders; seal the expired (LingerMs = 0) batches
        // here so awaited produces complete.
        ValueTask expire = accumulator.ExpireLingerAsync(CancellationToken.None);
        if (!expire.IsCompletedSuccessfully)
        {
            expire.AsTask().GetAwaiter().GetResult();
        }

        DateTimeOffset timestamp = DateTimeOffset.UnixEpoch;
        while (accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
        {
            accumulator.MarkBatchDeliveryComplete(batch);
            batch.CompleteSend(0, timestamp);
            accumulator.OnBatchExitsPipeline(batch);
            accumulator.ReleaseMemory(batch.DataSize);
            accumulator.ReturnReadyBatch(batch);
        }
    }

    internal static void SeedMetadata(KafkaProducer<string, string> producer, int partitionCount, string[] topics)
    {
        var partitions = new PartitionMetadata[partitionCount];
        for (int partition = 0; partition < partitionCount; partition++)
        {
            partitions[partition] = new PartitionMetadata
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = partition,
                LeaderId = 0,
                ReplicaNodes = [0],
                IsrNodes = [0],
            };
        }

        MetadataManager metadataManager = GetInstanceField<MetadataManager>(producer, "_metadataManager");
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 },
            ],
            ClusterId = "producer-produce-hot-path",
            ControllerId = 0,
            Topics = topics.Select(name => new TopicMetadata
            {
                ErrorCode = ErrorCode.None,
                Name = name,
                Partitions = partitions,
            }).ToArray(),
        });
        typeof(MetadataManager)
            .GetMethod(
                "UpdateMetadataClusterId",
                BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                [typeof(string)],
                modifiers: null)!
            .Invoke(metadataManager, ["producer-produce-hot-path"]);
        SetInstanceField(producer, "_initialized", true);
    }

    private static T GetInstanceField<T>(object target, string name)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        return (T)target.GetType().GetField(name, Flags)!.GetValue(target)!;
    }

    private static void SetInstanceField<T>(object target, string name, T value)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        target.GetType().GetField(name, Flags)!.SetValue(target, value);
    }
}
