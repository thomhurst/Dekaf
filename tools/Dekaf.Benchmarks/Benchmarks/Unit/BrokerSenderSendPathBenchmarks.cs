using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// One acked produce request of <see cref="BatchCount"/> batches, one per partition, through the
/// real send path: <c>BrokerSender.SendConnectionBucketAsync</c> hands the bucket to
/// <c>SendCoalescedAsync</c>, which snapshots the batch generations, leases the pinned connection,
/// pins the batches, builds the <c>ProduceRequest</c> from the slot's scratch (with topic IDs from
/// Produce v13), writes it and registers the <c>PendingResponse</c>. The in-memory connection
/// completes the write and the response synchronously, and the response is then handled by
/// <c>ProcessCompletedResponses</c>, so every invocation recycles the batches, the pending slot and
/// whatever arrays the send path holds for the request. The pending-response scan and the
/// response wake-up alone are measured by <see cref="BrokerSenderResponseScanBenchmarks"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every cost here is per request: the batch-array, generation and topic-ID storage, the pins and
/// liveness checks (one per batch), the request build, the pending-response registration and its
/// release. The scratch, the connection lease's pinned slot, the reusable response source and the
/// event channel are amortized per connection and created once in setup. Each invocation also initializes
/// <see cref="BatchCount"/> pooled batches with empty record sets, as the accumulator would hand
/// them over; they carry no records, so neither serialization nor per-record completion is measured.
/// </para>
/// <para>
/// The send loop is stopped in setup, so the measured thread owns the pending lists, and the sender
/// gets a fresh open event channel that each invocation drains. The private members are bound once
/// through reflection, and the send enters through <c>SendConnectionBucketAsync</c>, whose signature
/// does not depend on how <c>SendCoalescedAsync</c> receives its batches, so the fixture compiles
/// and runs against revisions that change that storage.
/// </para>
/// </remarks>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 5)]
public class BrokerSenderSendPathBenchmarks
{
    private const string Topic = "send-path";
    private static readonly Guid s_topicId = new("5e4d0001-0000-4000-8000-000000000001");

    private readonly BrokerSender.PartitionCarryOver _carryOver = new();
    private readonly Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData> _responseLookup = new();
    private readonly HashSet<string> _metadataRefreshTopics = new(StringComparer.Ordinal);
    private BrokerSender _sender = null!;
    private RecordAccumulator _accumulator = null!;
    private MetadataManager _metadata = null!;
    private SendTimeout _sendTimeout = null!;
    private ReadyBatchPool _readyBatchPool = null!;
    private List<BrokerSender.PendingResponse> _pending = null!;
    private Func<BrokerSender.ConnectionBucket[], BrokerSender.PartitionCarryOver, HashSet<string>, SendTimeout, ValueTask> _send = null!;
    private Action<BrokerSender.PartitionCarryOver, CancellationToken, Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData>?> _processResponses = null!;
    private ChannelReader<BrokerSender.SendLoopEvent> _events = null!;
    private BrokerSender.ConnectionBucket[] _buckets = null!;
    private TopicPartition[] _partitions = null!;
    private ReadyBatch[] _sent = null!;
    private int[] _sentGenerations = null!;
    private Action<RecordMetadata, Exception?>? _onDelivery;
    private int _succeeded;
    private Exception? _deliveryFailure;

    [Params(1, 8)]
    public int BatchCount
    {
        get; set;
    }

    /// <summary>Produce v9 addresses topics by name; v13 by topic ID, which the send path stores per batch.</summary>
    [Params(9, 13)]
    public int ApiVersion
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        int apiVersion = ApiVersion;
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            EnableAdaptiveConnections = false,
            EnableIdempotence = false,
            LingerMs = 1_000,
        };

        _partitions = new TopicPartition[BatchCount];
        var metadataPartitions = new PartitionMetadata[BatchCount];
        var responsePartitions = new ProduceResponsePartitionData[BatchCount];
        for (int i = 0; i < BatchCount; i++)
        {
            _partitions[i] = new TopicPartition(Topic, i);
            metadataPartitions[i] = new PartitionMetadata
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = i,
                LeaderId = 1,
                ReplicaNodes = [1],
                IsrNodes = [1],
            };
            responsePartitions[i] = new ProduceResponsePartitionData { Index = i, ErrorCode = ErrorCode.None, BaseOffset = i };
        }

        // Answered in request order. A topic array larger than the response pool's limit keeps the
        // response out of that pool, so the same instance answers every request unchanged.
        var responseTopics = new ProduceResponseTopicData[1025];
        responseTopics[0] = new ProduceResponseTopicData
        {
            Name = apiVersion >= 13 ? string.Empty : Topic,
            TopicId = apiVersion >= 13 ? s_topicId : Guid.Empty,
            PartitionCount = BatchCount,
            PartitionResponses = responsePartitions,
        };
        var connection = new Connection(new ProduceResponse { TopicCount = 1, Responses = responseTopics });
        var pool = new Pool(connection);
        _metadata = new MetadataManager(pool, options.BootstrapServers);
        _metadata.Metadata.Update(new MetadataResponse
        {
            Brokers = [new() { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics = [new() { ErrorCode = ErrorCode.None, Name = Topic, TopicId = s_topicId, Partitions = metadataPartitions }],
        });
        _accumulator = new RecordAccumulator(options);
        _sender = new BrokerSender(
            brokerId: 1,
            pool,
            _metadata,
            _accumulator,
            options,
            new CompressionCodecRegistry(),
            new PartitionInflightTracker(),
            getProduceApiVersion: () => apiVersion,
            setProduceApiVersion: static _ =>
            {
            },
            isTransactional: static () => false,
            tryEnsurePartitionsInTransaction: null,
            bumpEpoch: null,
            getProducerState: null,
            rerouteBatch: null,
            onAcknowledgement: null,
            logger: null);

        // Stop the send loop so it cannot send, time out or claim anything this fixture does.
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

        // The stopped loop completed its event channel; give the sender an open one, as a running
        // loop has, so the response-completion wake-up is published and drained each invocation.
        var events = Channel.CreateUnbounded<BrokerSender.SendLoopEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        senderType.GetField("_eventChannel", Instance)!.SetValue(_sender, events);
        _events = events.Reader;

        // Pin the slot's connection so every measured send takes the steady-state lease.
        _sendTimeout = new SendTimeout(timeoutMs: 1_500, CancellationToken.None);
        using (KafkaConnectionLease lease = await _sender.GetConnectionLeaseAtIndexAsync(0, _sendTimeout))
        {
            if (!ReferenceEquals(lease.Connection, connection))
            {
                throw new InvalidOperationException("The pool connection was not pinned.");
            }
        }

        _pending = ((List<BrokerSender.PendingResponse>[])senderType
            .GetField("_pendingResponsesByConnection", Instance)!
            .GetValue(_sender)!)[0];
        _readyBatchPool = (ReadyBatchPool)typeof(RecordAccumulator)
            .GetField("_readyBatchPool", Instance)!
            .GetValue(_accumulator)!;
        _processResponses = senderType
            .GetMethod("ProcessCompletedResponses", Instance)!
            .CreateDelegate<Action<BrokerSender.PartitionCarryOver, CancellationToken, Dictionary<BrokerSender.ProduceResponseKey, ProduceResponsePartitionData>?>>(_sender);
        _send = BindSend(senderType, options, BatchCount);

        _buckets = new BrokerSender.ConnectionBucket[1];
        _buckets[0].Batches = new ReadyBatch[BatchCount];
        _buckets[0].Generations = new int[BatchCount];
        _sent = new ReadyBatch[BatchCount];
        _sentGenerations = new int[BatchCount];

        // The failure paths recycle batches too, so recycling alone does not prove delivery. One
        // verified send gives each batch a delivery callback, which only the success path reports
        // without an exception; the measured sends carry no callbacks.
        _onDelivery = OnDelivery;
        if (Send() != BatchCount || _succeeded != BatchCount || _deliveryFailure is not null)
        {
            throw new InvalidOperationException(
                $"Every batch must be delivered successfully ({_succeeded} of {BatchCount}).",
                _deliveryFailure);
        }

        _onDelivery = null;
    }

    [Benchmark]
    public int SendAndAnswer()
    {
        return Send();
    }

    private int Send()
    {
        int count = BatchCount;
        Action<RecordMetadata, Exception?>? onDelivery = _onDelivery;
        ref BrokerSender.ConnectionBucket bucket = ref _buckets[0];
        for (int i = 0; i < count; i++)
        {
            // Delivery returns each record batch to its pool, so every batch gets its own rental,
            // as the accumulator's do.
            var recordBatch = RecordBatch.RentFromPool();
            recordBatch.Records = Array.Empty<Record>();
            ReadyBatch batch = _readyBatchPool.Rent();
            if (onDelivery is null)
            {
                batch.Initialize(
                    _partitions[i],
                    recordBatch,
                    completionSourcesArray: null,
                    completionSourcesCount: 0,
                    recordCount: 0,
                    dataSize: 100);
            }
            else
            {
                DeliveryCallback[] callbacks = ProducerContainerPools.Callbacks.Rent(1);
                callbacks[0] = new DeliveryCallback(onDelivery, TimestampMs: 0);
                batch.Initialize(
                    _partitions[i],
                    recordBatch,
                    completionSourcesArray: null,
                    completionSourcesCount: 0,
                    recordCount: 1,
                    dataSize: 100,
                    callbacks: callbacks,
                    callbackCount: 1);
            }

            batch.TrySetMemoryReleased();
            bucket.Batches[i] = batch;
            bucket.Generations[i] = batch.Generation;
            _sent[i] = batch;
            _sentGenerations[i] = batch.Generation;
        }

        bucket.Count = count;

        // Restart the budget the way the send loop does before each acked send.
        _sendTimeout.Restart();
        ValueTask send = _send(_buckets, _carryOver, _metadataRefreshTopics, _sendTimeout);
        if (!send.IsCompletedSuccessfully || _pending.Count != 1)
        {
            throw new InvalidOperationException("The send must complete synchronously and register one pending response.");
        }

        send.GetAwaiter().GetResult();
        _processResponses(_carryOver, CancellationToken.None, _responseLookup);
        if (_pending.Count != 0)
        {
            throw new InvalidOperationException("The answered response must be claimed.");
        }

        while (_events.TryRead(out _))
        {
        }

        int delivered = 0;
        for (int i = 0; i < count; i++)
        {
            if (_sent[i].IsCurrentIncarnation(_sentGenerations[i]))
            {
                throw new InvalidOperationException("An answered batch must be delivered and recycled.");
            }

            _sent[i] = null!;
            delivered++;
        }

        return delivered;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _sendTimeout.Dispose();
        await _sender.DisposeAsync();
        await _accumulator.DisposeAsync();
        await _metadata.DisposeAsync();
    }

    private void OnDelivery(RecordMetadata metadata, Exception? exception)
    {
        if (exception is null)
        {
            _succeeded++;
        }
        else
        {
            _deliveryFailure ??= exception;
        }
    }

    /// <summary>
    /// Binds slot 0's <c>SendConnectionBucketAsync</c> to a scratch of the private
    /// <c>ProduceRequestScratch</c> type, created as the send loop creates its own.
    /// </summary>
    private Func<BrokerSender.ConnectionBucket[], BrokerSender.PartitionCarryOver, HashSet<string>, SendTimeout, ValueTask> BindSend(
        Type senderType,
        ProducerOptions options,
        int capacity)
    {
        MethodInfo method = senderType.GetMethod("SendConnectionBucketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ParameterInfo[] parameters = method.GetParameters();
        Type scratchType = parameters[2].ParameterType;
        object scratch = Activator.CreateInstance(scratchType, options, new CompressionCodecRegistry(), capacity)!;

        ParameterExpression buckets = Expression.Parameter(typeof(BrokerSender.ConnectionBucket[]), "buckets");
        ParameterExpression carryOver = Expression.Parameter(typeof(BrokerSender.PartitionCarryOver), "carryOver");
        ParameterExpression refreshTopics = Expression.Parameter(typeof(HashSet<string>), "metadataRefreshTopics");
        ParameterExpression sendTimeout = Expression.Parameter(typeof(SendTimeout), "sendTimeout");
        MethodCallExpression call = Expression.Call(
            Expression.Constant(_sender),
            method,
            Expression.Constant(0),
            buckets,
            Expression.Constant(scratch, scratchType),
            carryOver,
            refreshTopics,
            sendTimeout);
        return Expression.Lambda<Func<BrokerSender.ConnectionBucket[], BrokerSender.PartitionCarryOver, HashSet<string>, SendTimeout, ValueTask>>(
                call, buckets, carryOver, refreshTopics, sendTimeout)
            .Compile();
    }

    /// <summary>
    /// Completes every pipelined write synchronously with the same answered response, through a
    /// reusable response source that holds the pending response's array-ownership claim, as the
    /// pooled response sources of a real connection do.
    /// </summary>
    private sealed class Connection(ProduceResponse response) : IKafkaConnection, IKafkaPipelinedWriteCompletionConnection
    {
        private readonly ResponseSource _source = new(response);

        public int BrokerId => 1;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedAfterWriteAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            (short token, int generation) = _source.Complete();
            return new ValueTask<PipelinedResponse<TResponse>>(
                new PipelinedResponse<TResponse>((IPipelinedResponseSource<TResponse>)(object)_source, token, generation));
        }

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithCallerTimeoutAfterWriteAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
        public ValueTask ConnectAsync(CancellationToken token = default)
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// One response at a time: each write resets the source and completes it, after the previous
    /// request has released its claim, so a leaked claim fails the run instead of skewing it.
    /// </summary>
    private sealed class ResponseSource(ProduceResponse response)
        : IPipelinedResponseSource<ProduceResponse>, IPipelinedResponseExternalOwnership
    {
        private ManualResetValueTaskSourceCore<ProduceResponse> _core;
        private int _generation;
        private int _retained;

        public (short Token, int Generation) Complete()
        {
            if (Volatile.Read(ref _retained) != 0)
            {
                throw new InvalidOperationException("The previous response still holds its ownership claim.");
            }

            _core.Reset();
            _core.SetResult(response);
            return (_core.Version, ++_generation);
        }

        public ProduceResponse GetResult(short token)
        {
            return _core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
        }

        public void Abandon(short token)
        {
        }

        public bool TryRetainExternalOwner(int generation)
        {
            return generation == _generation && Interlocked.CompareExchange(ref _retained, 1, 0) == 0;
        }

        public bool TryReleaseExternalOwner(int generation)
        {
            return generation == _generation && Interlocked.CompareExchange(ref _retained, 0, 1) == 1;
        }
    }

    private sealed class Pool(IKafkaConnection connection) : IConnectionPool
    {
        public ValueTask<IKafkaConnection> GetConnectionAsync(int brokerId, CancellationToken token = default)
        {
            return ValueTask.FromResult(connection);
        }
        public ValueTask<IKafkaConnection> GetConnectionAsync(string host, int port, CancellationToken token = default)
        {
            return ValueTask.FromResult(connection);
        }
        public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(int brokerId, int index, CancellationToken token = default)
        {
            return ValueTask.FromResult(connection);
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
