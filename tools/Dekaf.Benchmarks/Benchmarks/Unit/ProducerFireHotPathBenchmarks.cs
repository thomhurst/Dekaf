using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks.Sources;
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
/// Broker-free benchmark for the complete keyed <see cref="KafkaProducer{TKey,TValue}.FireAsync(string,TKey,TValue)"/>
/// front-end: metadata cache, serialization, partitioning, timestamping, and accumulator append.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 3)]
public class ProducerFireHotPathBenchmarks
{
    private const string Topic = "producer-fire-hot-path";
    private const long FixtureCapacityBytes = 1L << 30;
    private static readonly string[] s_keys = BenchmarkData.CreateKeys(10_000);

    private KafkaProducer<string, string> _producer = null!;
    private RecordAccumulator _accumulator = null!;
    private CancellationTokenSource _drainerCts = null!;
    private Thread _drainerThread = null!;
    private string _value = null!;
    private ProducerMessage<string, string>[] _messages = null!;
    private ActivityListener? _activityListener;

    [Params(1000)]
    public int MessageSize
    {
        get; set;
    }

    [Params(0, 10)]
    public int DeliveryLatencyTargetMs
    {
        get; set;
    }

    [Params(1, 12)]
    public int PartitionCount
    {
        get; set;
    }

    [Params(false, true)]
    public bool TracingEnabled
    {
        get; set;
    }

    [Params(false, true)]
    public bool UsePreparedSerializer
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        _producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "producer-fire-hot-path",
                BufferMemory = (ulong)FixtureCapacityBytes,
                BatchSize = 1_048_576,
                LingerMs = 1_000,
                RequestTimeoutMs = 500,
                DeliveryTimeoutMs = 1_000,
                CloseTimeoutMs = 1_000,
                EnableIdempotence = false,
                DeliveryLatencyTargetMs = DeliveryLatencyTargetMs,
                // Keep admission non-blocking so this measures front-end CPU, not drainer scheduling.
                UnackedByteBudgetCapOverride = FixtureCapacityBytes,
            },
            Serializers.String,
            UsePreparedSerializer ? PreparedStringSerializer.Instance : Serializers.String);

        if (TracingEnabled)
        {
            _activityListener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == Diagnostics.DekafDiagnostics.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
            };
            ActivitySource.AddActivityListener(_activityListener);
        }

        await StopBackgroundLoopsAsync(_producer).ConfigureAwait(false);
        SeedMetadata(_producer, PartitionCount);
        SetInstanceField(_producer, "_initialized", true);

        _accumulator = _producer.RecordAccumulator;
        if (_accumulator.GetBrokerUnackedBudget(brokerId: 0) is { } budget)
        {
            // Measure admission bookkeeping, not an intentionally-tight adaptive window.
            // The stopped sender cannot provide real acknowledgement pacing, so keep the
            // explicit benchmark cap published while the drainer releases each charge.
            SetInstanceField(budget, "_budgetBytes", FixtureCapacityBytes);
        }

        _value = new string('x', MessageSize);
        _messages = new ProducerMessage<string, string>[100];
        for (int i = 0; i < _messages.Length; i++)
        {
            _messages[i] = new ProducerMessage<string, string>
            {
                Topic = Topic,
                Key = s_keys[i],
                Value = _value
            };
        }

        _drainerCts = new CancellationTokenSource();
        _drainerThread = new Thread(() => DrainLoop(_drainerCts.Token))
        {
            IsBackground = true,
            Name = "producer-fire-hot-path-drainer",
            Priority = ThreadPriority.Highest,
        };
        _drainerThread.Start();

        FireBatch();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _drainerCts.Cancel();
        _drainerThread.Join();
        _drainerCts.Dispose();
        _activityListener?.Dispose();

        await _producer.DisposeAsync().ConfigureAwait(false);
    }

    [Benchmark(OperationsPerInvoke = 100)]
    public void FireBatch()
    {
        for (int i = 0; i < 100; i++)
        {
            ValueTask result = _producer.FireAsync(_messages[i]);
            if (!result.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException(
                    $"Producer front-end became asynchronous; benchmark fixture failed to keep its drainer ahead. " +
                    $"BufferedBytes={_accumulator.BufferedBytes}, PendingAppends={_accumulator.PendingAppendCountForTest}.");
            }
        }
    }

    private void DrainLoop(CancellationToken cancellationToken)
    {
        var spinner = new SpinWait();
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_accumulator.TryDrainPublishedBatch(out ReadyBatch? batch))
            {
                _accumulator.OnBatchExitsPipeline(batch);
                _accumulator.ReleaseMemory(batch.DataSize);
                _accumulator.ReturnReadyBatch(batch);
                spinner.Reset();
            }
            else
            {
                spinner.SpinOnce();
            }
        }
    }

    private static void SeedMetadata(KafkaProducer<string, string> producer, int partitionCount)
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
            ClusterId = "producer-fire-hot-path",
            ControllerId = 0,
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions = partitions,
                },
            ],
        });
        typeof(MetadataManager)
            .GetMethod(
                "UpdateMetadataClusterId",
                BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                [typeof(string)],
                modifiers: null)!
            .Invoke(metadataManager, ["producer-fire-hot-path"]);
    }

    private static ValueTask StopBackgroundLoopsAsync(KafkaProducer<string, string> producer)
    {
        return producer.StopSenderLoopsForTestingAsync();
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

    private sealed class PreparedStringSerializer : ISerializer<string>, IAsyncSerializerPreparer<string>
    {
        internal static readonly PreparedStringSerializer Instance = new();

        public ValueTask PrepareAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return new(CompletedPreparationSource.Instance, 0);
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
#if NET10_0_OR_GREATER
            , allows ref struct
#endif
        {
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    // Source-backed like a pooled custom preparer, so the measured fast path includes consuming
    // the completed ValueTask through IValueTaskSource.GetResult.
    private sealed class CompletedPreparationSource : IValueTaskSource
    {
        internal static readonly CompletedPreparationSource Instance = new();

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return ValueTaskSourceStatus.Succeeded;
        }

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            continuation(state);
        }

        public void GetResult(short token)
        {
        }
    }
}
