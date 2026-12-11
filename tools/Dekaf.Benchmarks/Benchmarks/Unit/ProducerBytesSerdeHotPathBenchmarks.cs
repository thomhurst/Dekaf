using System.Reflection;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Broker-free benchmark for <see cref="KafkaProducer{TKey,TValue}.FireAsync(string,TKey,TValue)"/> with the
/// built-in <c>byte[]</c> and <see cref="ReadOnlyMemory{T}"/> serdes, whose payload is copied straight
/// from caller memory into the batch (issue #4913). The large case is above the 1 MiB cap of the
/// thread-local serialization buffer, which used to allocate a new buffer for every such record.
/// With <see cref="HeaderCount"/> above zero every record carries headers, which append on the
/// single-lock path without renting a pooled header array (issue #4935).
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 3)]
public class ProducerBytesSerdeHotPathBenchmarks
{
    private const string Topic = "producer-bytes-serde-hot-path";
    private const long FixtureCapacityBytes = 1L << 30;
    private const int FiresPerInvoke = 16;

    private KafkaProducer<byte[], byte[]>? _byteArrayProducer;
    private KafkaProducer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>? _rawBytesProducer;
    private RecordAccumulator _accumulator = null!;
    private CancellationTokenSource _drainerCts = null!;
    private Thread _drainerThread = null!;
    private byte[][] _keys = null!;
    private byte[] _value = null!;
    private ProducerMessage<byte[], byte[]>[] _byteArrayMessages = [];
    private ProducerMessage<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>[] _rawBytesMessages = [];

    public enum BytesSerde
    {
        ByteArray,
        RawBytes,
    }

    [Params(BytesSerde.ByteArray, BytesSerde.RawBytes)]
    public BytesSerde Serde
    {
        get; set;
    }

    [Params(1_000, 2_097_152)]
    public int ValueSize
    {
        get; set;
    }

    [Params(0, 2)]
    public int HeaderCount
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "producer-bytes-serde-hot-path",
            BufferMemory = (ulong)FixtureCapacityBytes,
            // Batches larger than the 2 MiB record keep the arena pooled, so the large case measures
            // the serialization path rather than one-off oversized batch buffers.
            BatchSize = 4 * 1_048_576,
            MaxRequestSize = 8 * 1_048_576,
            LingerMs = 1_000,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1_000,
            CloseTimeoutMs = 1_000,
            EnableIdempotence = false,
            // Keep admission non-blocking so this measures front-end CPU, not drainer scheduling.
            UnackedByteBudgetCapOverride = FixtureCapacityBytes,
        };

        object producer;
        if (Serde == BytesSerde.ByteArray)
        {
            _byteArrayProducer = new KafkaProducer<byte[], byte[]>(options, Serializers.ByteArray, Serializers.ByteArray);
            await _byteArrayProducer.StopSenderLoopsForTestingAsync().ConfigureAwait(false);
            SeedMetadata(_byteArrayProducer);
            _accumulator = _byteArrayProducer.RecordAccumulator;
            producer = _byteArrayProducer;
        }
        else
        {
            _rawBytesProducer = new KafkaProducer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>(
                options, Serializers.RawBytes, Serializers.RawBytes);
            await _rawBytesProducer.StopSenderLoopsForTestingAsync().ConfigureAwait(false);
            SeedMetadata(_rawBytesProducer);
            _accumulator = _rawBytesProducer.RecordAccumulator;
            producer = _rawBytesProducer;
        }

        SetInstanceField(producer, "_initialized", true);
        if (_accumulator.GetBrokerUnackedBudget(brokerId: 0) is { } budget)
        {
            SetInstanceField(budget, "_budgetBytes", FixtureCapacityBytes);
        }

        _keys = new byte[FiresPerInvoke][];
        for (int i = 0; i < _keys.Length; i++)
        {
            _keys[i] = BitConverter.GetBytes(i);
        }

        _value = new byte[ValueSize];
        Random.Shared.NextBytes(_value);
        if (HeaderCount > 0)
        {
            CreateMessages();
        }

        _drainerCts = new CancellationTokenSource();
        _drainerThread = new Thread(() => DrainLoop(_drainerCts.Token))
        {
            IsBackground = true,
            Name = "producer-bytes-serde-hot-path-drainer",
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

        if (_byteArrayProducer is not null)
        {
            await _byteArrayProducer.DisposeAsync().ConfigureAwait(false);
        }

        if (_rawBytesProducer is not null)
        {
            await _rawBytesProducer.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Benchmark(OperationsPerInvoke = FiresPerInvoke)]
    public void FireBatch()
    {
        KafkaProducer<byte[], byte[]>? byteArrayProducer = _byteArrayProducer;
        bool withHeaders = HeaderCount > 0;
        for (int i = 0; i < FiresPerInvoke; i++)
        {
            ValueTask result = (byteArrayProducer is not null, withHeaders) switch
            {
                (true, false) => byteArrayProducer!.FireAsync(Topic, _keys[i], _value),
                (true, true) => byteArrayProducer!.FireAsync(_byteArrayMessages[i]),
                (false, false) => _rawBytesProducer!.FireAsync(Topic, _keys[i], _value),
                (false, true) => _rawBytesProducer!.FireAsync(_rawBytesMessages[i]),
            };
            if (!result.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException(
                    $"Producer front-end became asynchronous; benchmark fixture failed to keep its drainer ahead. " +
                    $"BufferedBytes={_accumulator.BufferedBytes}, PendingAppends={_accumulator.PendingAppendCountForTest}.");
            }
        }
    }

    /// <summary>
    /// One message per key, reused across invocations, so the header-bearing cases measure the
    /// append rather than message and header construction.
    /// </summary>
    private void CreateMessages()
    {
        _byteArrayMessages = new ProducerMessage<byte[], byte[]>[FiresPerInvoke];
        _rawBytesMessages = new ProducerMessage<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>[FiresPerInvoke];
        for (int i = 0; i < FiresPerInvoke; i++)
        {
            var headers = new Headers(HeaderCount);
            for (int h = 0; h < HeaderCount; h++)
            {
                headers.Add($"header-{h}", $"value-{h}-{i}");
            }

            _byteArrayMessages[i] = new ProducerMessage<byte[], byte[]>
            {
                Topic = Topic,
                Key = _keys[i],
                Value = _value,
                Headers = headers,
            };
            _rawBytesMessages[i] = new ProducerMessage<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>
            {
                Topic = Topic,
                Key = _keys[i],
                Value = _value,
                Headers = headers,
            };
        }
    }

    private void DrainLoop(CancellationToken cancellationToken)
    {
        var spinner = new SpinWait();
        while (!cancellationToken.IsCancellationRequested)
        {
            // Drain only published batches: the sealing thread publishes a batch after its last touch,
            // and consuming the notifications keeps the ready-partition queue from growing.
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

    private static void SeedMetadata<TKey, TValue>(KafkaProducer<TKey, TValue> producer)
    {
        MetadataManager metadataManager = GetInstanceField<MetadataManager>(producer, "_metadataManager");
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 },
            ],
            ClusterId = "producer-bytes-serde-hot-path",
            ControllerId = 0,
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 0,
                            ReplicaNodes = [0],
                            IsrNodes = [0],
                        },
                    ],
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
            .Invoke(metadataManager, ["producer-bytes-serde-hot-path"]);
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
