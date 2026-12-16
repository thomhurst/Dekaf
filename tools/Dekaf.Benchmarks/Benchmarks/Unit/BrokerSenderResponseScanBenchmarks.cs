using System.Buffers;
using System.Reflection;
using System.Threading.Channels;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Compression;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// The send loop's per-response work outside response handling. <see cref="ScanUnansweredResponses"/>
/// measures the pending-response scan in <c>BrokerSender.ProcessCompletedResponses</c>: the send loop
/// runs it every time it wakes, and with a pipelined connection most entries are still on the wire.
/// Every entry here is unanswered, so each call measures the per-entry scan cost alone, without the
/// response handling that follows a claim. <see cref="WakeOnResponseCompletion"/> measures the
/// wake-up each completed response raises for the loop, and drains the event it publishes as the
/// loop would. <see cref="ProcessAnsweredResponse"/> measures handling one answered request of
/// <see cref="PendingCount"/> batches, one per partition, behind the unanswered entries: pairing the
/// response partitions with the batches, and storing and releasing the request's batches. The send
/// loop is stopped in setup, so the measured thread owns the pending lists, and
/// the sender gets a fresh open event channel, because the stopped loop completed its own. The
/// private members are bound once through reflection, so the fixture compiles against revisions
/// that do not expose them.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 5)]
public class BrokerSenderResponseScanBenchmarks
{
    private static readonly ReadyBatch[] s_emptyBatches = [];
    private static readonly int[] s_emptyGenerations = [];

    private readonly TaskCompletionSource<ProduceResponse> _unanswered =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly BrokerSender.PartitionCarryOver _carryOver = new();
    private readonly Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData> _responseLookup = new();
    private BrokerSender _sender = null!;
    private BrokerSender _idleSender = null!;
    private readonly AsyncAutoResetSignal _idle = new();
    private IdleChannel _idleEvents = null!;
    private RecordAccumulator _accumulator = null!;
    private MetadataManager _metadata = null!;
    private List<BrokerSender.PendingResponse> _pending = null!;
    private Action<BrokerSender.PartitionCarryOver, CancellationToken, Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData>?> _scan = null!;
    private Action _responseCompletionCallback = null!;
    private ChannelReader<BrokerSender.SendLoopEvent> _events = null!;
    private ReadyBatchPool _readyBatchPool = null!;
    private TopicPartition[] _answeredPartitions = null!;
    private PipelinedResponse<ProduceResponse> _answered;

    [Params(1, 8)]
    public int PendingCount
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            EnableAdaptiveConnections = false,
            EnableIdempotence = false,
            LingerMs = 1_000,
        };
        var pool = new Pool();
        _metadata = new MetadataManager(pool, options.BootstrapServers);
        _accumulator = new RecordAccumulator(options);

        BrokerSender CreateSender(Channel<BrokerSender.SendLoopEvent>? events)
        {
            return new(
                brokerId: 1,
                pool,
                _metadata,
                _accumulator,
                options,
                new CompressionCodecRegistry(),
                new PartitionInflightTracker(),
                getProduceApiVersion: static () => 9,
                setProduceApiVersion: static _ =>
                {
                },
                isTransactional: static () => false,
                tryEnsurePartitionsInTransaction: null,
                bumpEpoch: null,
                getProducerState: null,
                rerouteBatch: null,
                onAcknowledgement: null,
                logger: null,
                eventChannel: events);
        }

        _sender = CreateSender(null);

        // Stop the send loop so it cannot scan, time out or claim the entries added below.
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        Type senderType = typeof(BrokerSender);
        ((CancellationTokenSource)senderType.GetField("_cts", Instance)!.GetValue(_sender)!).Cancel();
        try
        {
            await ((Task)senderType.GetField("_sendLoopTask", Instance)!.GetValue(_sender)!).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _pending = ((List<BrokerSender.PendingResponse>[])senderType
            .GetField("_pendingResponsesByConnection", Instance)!
            .GetValue(_sender)!)[0];
        for (int i = 0; i < PendingCount; i++)
        {
            _pending.Add(new BrokerSender.PendingResponse(
                new PipelinedResponse<ProduceResponse>(_unanswered.Task),
                s_emptyBatches,
                s_emptyGenerations,
                topicIds: null,
                apiVersion: 12,
                count: 1,
                encodedBytes: 0,
                dataBytes: 0,
                requestStartTime: 0,
                default));
        }

        _scan = senderType
            .GetMethod("ProcessCompletedResponses", Instance)!
            .CreateDelegate<Action<BrokerSender.PartitionCarryOver, CancellationToken, Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData>?>>(_sender);
        _responseCompletionCallback = (Action)senderType
            .GetField("_responseCompletionCallback", Instance)!
            .GetValue(_sender)!;

        // The stopped loop completed its event channel on exit, so the callback's write would be
        // rejected. Give the sender an open channel, as a running loop has, and check that one
        // callback publishes one readable event.
        var events = Channel.CreateUnbounded<BrokerSender.SendLoopEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        senderType.GetField("_eventChannel", Instance)!.SetValue(_sender, events);
        _events = events.Reader;
        if (!WakeOnResponseCompletion() || _events.TryRead(out _))
        {
            throw new InvalidOperationException("A response completion must publish exactly one event.");
        }

        _idleEvents = new IdleChannel(_idle);
        _idleSender = CreateSender(_idleEvents);
        await _idle.WaitAsync(Timeout.Infinite).ConfigureAwait(false);

        // One topic, one partition per batch, answered in request order. A topic array larger than
        // the response pool's limit keeps this response out of the pool, so it is reused unchanged.
        _readyBatchPool = (ReadyBatchPool)typeof(RecordAccumulator)
            .GetField("_readyBatchPool", Instance)!
            .GetValue(_accumulator)!;
        _answeredPartitions = new TopicPartition[PendingCount];
        var partitions = new ProduceResponsePartitionData[PendingCount];
        for (int i = 0; i < PendingCount; i++)
        {
            _answeredPartitions[i] = new TopicPartition("answered", i);
            partitions[i] = new ProduceResponsePartitionData { Index = i, ErrorCode = ErrorCode.None, BaseOffset = i };
        }

        var responses = new ProduceResponseTopicData[1025];
        responses[0] = new ProduceResponseTopicData
        {
            Name = "answered",
            PartitionCount = PendingCount,
            PartitionResponses = partitions,
        };
        _answered = new PipelinedResponse<ProduceResponse>(
            Task.FromResult(new ProduceResponse { TopicCount = 1, Responses = responses }));
        if (ProcessAnsweredResponse() != PendingCount)
        {
            throw new InvalidOperationException("The answered response must be claimed and its batches delivered.");
        }
    }

    [Benchmark]
    public int ScanUnansweredResponses()
    {
        _scan(_carryOver, CancellationToken.None, _responseLookup);
        if (_pending.Count != PendingCount)
        {
            throw new InvalidOperationException("An unanswered response must stay pending.");
        }

        return _pending.Count;
    }

    [Benchmark]
    public int ProcessAnsweredResponse()
    {
        int count = PendingCount;
        ReadyBatch[] batches = ArrayPool<ReadyBatch>.Shared.Rent(count);
        int[] generations = ArrayPool<int>.Shared.Rent(count);
        for (int i = 0; i < count; i++)
        {
            // Delivery returns each record batch to its pool, so every batch gets its own rental,
            // as the accumulator's do; a shared instance would skip that return after the first call.
            var recordBatch = RecordBatch.RentFromPool();
            recordBatch.Records = Array.Empty<Record>();
            ReadyBatch batch = _readyBatchPool.Rent();
            batch.Initialize(
                _answeredPartitions[i],
                recordBatch,
                completionSourcesArray: null,
                completionSourcesCount: 0,
                recordCount: 0,
                dataSize: 100);
            batch.TrySetMemoryReleased();
            batches[i] = batch;
            generations[i] = batch.Generation;
        }

        _pending.Add(new BrokerSender.PendingResponse(
            _answered,
            batches,
            generations,
            topicIds: null,
            apiVersion: 9,
            count,
            encodedBytes: 0,
            dataBytes: 0,
            requestStartTime: 0,
            default));
        _scan(_carryOver, CancellationToken.None, _responseLookup);

        // Revisions that take ownership of these arrays return them cleared; later ones copy them.
        int delivered = batches[0] is null ? count : 0;
        if (delivered == 0)
        {
            for (int i = 0; i < count; i++)
            {
                if (batches[i].IsCurrentIncarnation(generations[i]))
                {
                    throw new InvalidOperationException("An answered batch must be delivered and recycled.");
                }

                delivered++;
            }

            ArrayPool<ReadyBatch>.Shared.Return(batches, clearArray: true);
            ArrayPool<int>.Shared.Return(generations);
        }

        if (_pending.Count != PendingCount)
        {
            throw new InvalidOperationException("Only the answered response may be claimed.");
        }

        return delivered;
    }

    [Benchmark]
    public bool WakeOnResponseCompletion()
    {
        _responseCompletionCallback();
        if (!_events.TryRead(out _))
        {
            throw new InvalidOperationException("A response completion must publish an event.");
        }

        return true;
    }

    /// <summary>Wake a live sender and wait for it to return to its empty channel.</summary>
    [Benchmark]
    public ValueTask<bool> IdleSenderRoundTrip()
    {
        if (!_idleEvents.Writer.TryWrite(BrokerSender.SendLoopEvent.Unmute()))
        {
            throw new InvalidOperationException("The idle sender exited.");
        }

        return _idle.WaitAsync(Timeout.Infinite);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _idleSender.DisposeAsync().ConfigureAwait(false);
        _idle.Dispose();
        _pending.Clear();
        await _sender.DisposeAsync();
        await _accumulator.DisposeAsync();
        await _metadata.DisposeAsync();
    }

    // The sender's idle hook runs before WaitToReadAsync, so a fast writer could skip the wait.
    // Observe the underlying channel on both revisions without wrapping its ValueTask.
    private sealed class IdleChannel : Channel<BrokerSender.SendLoopEvent>
    {
        public IdleChannel(AsyncAutoResetSignal idle)
        {
            var channel = Channel.CreateUnbounded<BrokerSender.SendLoopEvent>(
                new UnboundedChannelOptions { SingleReader = true });
            Reader = new IdleReader(channel.Reader, idle);
            Writer = channel.Writer;
        }

        private sealed class IdleReader(ChannelReader<BrokerSender.SendLoopEvent> reader, AsyncAutoResetSignal idle)
            : ChannelReader<BrokerSender.SendLoopEvent>
        {
            public override bool TryPeek(out BrokerSender.SendLoopEvent item)
            {
                return reader.TryPeek(out item);
            }

            public override bool TryRead(out BrokerSender.SendLoopEvent item)
            {
                return reader.TryRead(out item);
            }

            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
            {
                ValueTask<bool> wait = reader.WaitToReadAsync(cancellationToken);
                if (!wait.IsCompleted)
                {
                    idle.Signal();
                }

                return wait;
            }
        }
    }

    private sealed class Pool : IConnectionPool
    {
        public ValueTask<IKafkaConnection> GetConnectionAsync(int brokerId, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }
        public ValueTask<IKafkaConnection> GetConnectionAsync(string host, int port, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }
        public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(int brokerId, int index, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }
        public void RegisterBroker(int id, string host, int port)
        {
        }
        public ValueTask<int> ScaleConnectionGroupAsync(int id, int count, CancellationToken token = default)
        {
            return ValueTask.FromResult(1);
        }
        public ValueTask<IKafkaConnection?> ShrinkConnectionGroupAsync(int id, int count, CancellationToken token = default)
        {
            return ValueTask.FromResult<IKafkaConnection?>(null);
        }
        public ValueTask RemoveConnectionAsync(int id)
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask CloseAllAsync()
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
