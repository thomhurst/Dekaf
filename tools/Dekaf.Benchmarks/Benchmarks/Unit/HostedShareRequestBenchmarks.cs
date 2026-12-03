using System.Buffers;
using System.Linq.Expressions;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Telemetry;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>Steady-state share request construction, lease use and reply bookkeeping.</summary>
[MemoryDiagnoser]
public class HostedShareRequestBenchmarks
{
    [Params(false, true)]
    public bool Hosted
    {
        get; set;
    }

    [Params(1, 16)]
    public int PartitionCount
    {
        get; set;
    }

    internal ShareRequestTelemetryMode TelemetryMode
    {
        get; set;
    }

    private KafkaShareConsumer<string, string> _consumer = null!;
    private MetadataManager _metadata = null!;
    private Connection _connection = null!;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<TopicPartition> _partitions = [];
    private readonly Dictionary<TopicPartition, List<AcknowledgementBatchData>> _acknowledgements = [];
    private readonly List<ShareConsumeResult<string, string>> _records = [];
    private Func<int, List<TopicPartition>, Dictionary<TopicPartition, List<AcknowledgementBatchData>>,
        CancellationToken, Task> _fetch = null!;
    private Func<int, Dictionary<TopicPartition, List<AcknowledgementBatchData>>, bool,
        CancellationToken, Task> _acknowledge = null!;
    private Func<int, List<TopicPartition>, CancellationToken, Task> _close = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        var topicId = Guid.NewGuid();
        var metadataPartitions = new PartitionMetadata[PartitionCount];
        var fetchPartitions = new ShareFetchResponsePartition[PartitionCount];
        var acknowledgePartitions = new ShareAcknowledgeResponsePartition[PartitionCount];
        for (int index = 0; index < PartitionCount; index++)
        {
            var partition = new TopicPartition("topic", index);
            _partitions.Add(partition);
            _acknowledgements.Add(partition,
                [new AcknowledgementBatchData(42, 42, [(byte)AcknowledgeType.Accept])]);
            metadataPartitions[index] = new PartitionMetadata
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = index,
                LeaderId = 1,
                ReplicaNodes = [1],
                IsrNodes = [1]
            };
            fetchPartitions[index] = new ShareFetchResponsePartition
            {
                PartitionIndex = index,
                CurrentLeader = new(),
                AcquiredRecords = []
            };
            acknowledgePartitions[index] = new ShareAcknowledgeResponsePartition
            {
                PartitionIndex = index,
                CurrentLeader = new()
            };
        }

        var metadata = new MetadataResponse
        {
            Brokers = [new() { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics = [new() { ErrorCode = ErrorCode.None, Name = "topic", TopicId = topicId, Partitions = metadataPartitions }]
        };
        Connection connection = _connection = new Connection(
            new()
            {
                ErrorCode = ErrorCode.None,
                Responses = [new() { TopicId = topicId, Partitions = fetchPartitions }],
                NodeEndpoints = []
            },
            new()
            {
                Responses = [new() { TopicId = topicId, Partitions = acknowledgePartitions }],
                NodeEndpoints = []
            });
        var pool = new Pool(connection);
        _metadata = new MetadataManager(pool, ["localhost:9092"]);
        _metadata.Metadata.Update(metadata);
        _metadata.SetApiVersion(ApiKey.ShareFetch, 2, 2);
        _metadata.SetApiVersion(ApiKey.ShareAcknowledge, 2, 2);
        _consumer = new KafkaShareConsumer<string, string>(
            new()
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "benchmark",
                AcknowledgementMode = ShareAcknowledgementMode.Explicit
            },
            Serializers.String, Serializers.String, pool, _metadata);
        if (Hosted)
        {
            ShareAcknowledgementCommitCallback observer = static _ =>
            {
            };
            MethodInfo? hostedOverload = typeof(IHostedShareConsumer).GetMethod("ObserveAcknowledgements",
                [typeof(ShareAcknowledgementCommitCallback), typeof(CancellationToken)]);
            if (hostedOverload is null)
            {
                ((IHostedShareConsumer)_consumer).ObserveAcknowledgements(observer);
            }
            else
            {
                hostedOverload.Invoke(_consumer, [observer, _shutdown.Token]);
            }
        }

        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var collector = (ClientTelemetryMetricCollector)typeof(KafkaShareConsumer<string, string>)
            .GetField("_telemetryMetricCollector", Flags)!.GetValue(_consumer)!;
        if (TelemetryMode != ShareRequestTelemetryMode.Unsubscribed)
        {
            collector.ShareConsumerMetrics!.Subscribe(["org.apache.kafka.consumer.share."]);
        }

        typeof(KafkaShareConsumer<string, string>).GetField("_initialized", Flags)!.SetValue(_consumer, true);
        object coordinator = typeof(KafkaShareConsumer<string, string>).GetField("_coordinator", Flags)!.GetValue(_consumer)!;
        typeof(ShareConsumerCoordinator).GetField("_memberId", Flags)!.SetValue(coordinator, "benchmark-member");
        _fetch = typeof(KafkaShareConsumer<string, string>).GetMethod("SendShareFetchForPartitionsAsync", Flags)!
            .CreateDelegate<Func<int, List<TopicPartition>, Dictionary<TopicPartition, List<AcknowledgementBatchData>>, CancellationToken, Task>>(_consumer);
        _close = typeof(KafkaShareConsumer<string, string>).GetMethod("CloseSessionForBrokerAsync", Flags)!
            .CreateDelegate<Func<int, List<TopicPartition>, CancellationToken, Task>>(_consumer);
        // Bind the direct-call adapter outside measurement for both snapshot-aware and older signatures.
        MethodInfo acknowledge = typeof(KafkaShareConsumer<string, string>).GetMethod("SendAcknowledgeAsync", Flags)!;
        ParameterExpression broker = Expression.Parameter(typeof(int));
        ParameterExpression acknowledgements = Expression.Parameter(typeof(Dictionary<TopicPartition, List<AcknowledgementBatchData>>));
        ParameterExpression retry = Expression.Parameter(typeof(bool));
        ParameterExpression cancellation = Expression.Parameter(typeof(CancellationToken));
        ParameterInfo[] parameters = acknowledge.GetParameters();
        var arguments = new Expression[parameters.Length];
        arguments[0] = broker;
        arguments[1] = acknowledgements;
        arguments[2] = retry;
        for (int index = 3; index < parameters.Length; index++)
        {
            ParameterInfo parameter = parameters[index];
            if (parameter.ParameterType == typeof(CancellationToken))
            {
                arguments[index] = cancellation;
                continue;
            }

            object? value = parameter.ParameterType == typeof(IReadOnlyDictionary<string, TopicInfo>)
                ? _metadata.Metadata.CaptureSnapshot().Topics
                : parameter.DefaultValue;
            arguments[index] = Expression.Constant(value, parameter.ParameterType);
        }

        _acknowledge = Expression.Lambda<Func<int, Dictionary<TopicPartition, List<AcknowledgementBatchData>>, bool, CancellationToken, Task>>(
            Expression.Call(Expression.Constant(_consumer), acknowledge, arguments),
            broker, acknowledgements, retry, cancellation).Compile();
        // Commit measures dispositions from delivered records, including the acquisition
        // identity supplied by the parser. Build the records once outside measurement.
        var bytes = new ArrayBufferWriter<byte>();
        using var source = new RecordBatch
        {
            BaseOffset = 42,
            Records = [new Record { IsKeyNull = true, Value = "value"u8.ToArray() }]
        };
        source.Write(bytes);
        Func<TopicInfo, ShareFetchResponsePartition, int, List<ShareConsumeResult<string, string>>> parse = typeof(KafkaShareConsumer<string, string>).GetMethod("ParsePartitionRecords", Flags)!
            .CreateDelegate<Func<TopicInfo, ShareFetchResponsePartition, int, List<ShareConsumeResult<string, string>>>>(_consumer);
        TopicInfo topic = _metadata.Metadata.GetTopic(topicId)!;
        foreach (TopicPartition partition in _partitions)
        {
            var response = new ShareFetchResponsePartition
            {
                PartitionIndex = partition.Partition,
                CurrentLeader = new(),
                AcquiredRecords = [new() { FirstOffset = 42, LastOffset = 42, DeliveryCount = 1 }],
                RecordBytes = bytes.WrittenMemory
            };
            _records.Add(parse(topic, response, 1).Single());
        }

        await ShareFetch();
        await ShareAcknowledge();
        var sessions = (ShareSessionManager)typeof(KafkaShareConsumer<string, string>)
            .GetField("_sessionManager", Flags)!.GetValue(_consumer)!;
        if (connection.RequestCount != 2 || sessions.GetSessionEpoch(1) != 1)
        {
            throw new InvalidOperationException("Both request paths must complete successful broker bookkeeping.");
        }

        await Commit();
        if (connection.RequestCount != 3 || sessions.GetSessionEpoch(1) != 2)
        {
            throw new InvalidOperationException("Commit must submit its tracked acknowledgement outcomes.");
        }

        if (TelemetryMode == ShareRequestTelemetryMode.Disabled)
        {
            collector.ShareConsumerMetrics!.Disable();
        }
    }

    // Costs are per request with PartitionCount acknowledgement batches. Cached replies exclude
    // network I/O, parsing, delivery and shutdown; setup binds delegates outside measurement.
    [Benchmark]
    public Task ShareFetch()
    {
        return _fetch(1, _partitions, _acknowledgements, CancellationToken.None);
    }

    [Benchmark]
    public Task ShareAcknowledge()
    {
        return _acknowledge(1, _acknowledgements, false, CancellationToken.None);
    }

    internal Task CloseSession()
    {
        return _close(1, _partitions, CancellationToken.None);
    }

    [Benchmark]
    public ValueTask Commit()
    {
        for (int index = 0; index < _records.Count; index++)
        {
            _consumer.Acknowledge(_records[index], AcknowledgeType.Accept);
        }

        return _consumer.CommitAsync();
    }

    internal ValueTask CommitWithDeferredReply()
    {
        _connection.DeferAcknowledgement = true;
        try
        {
            ValueTask pending = Commit();
            if (pending.IsCompleted)
            {
                throw new InvalidOperationException("Commit must suspend until the broker reply is released.");
            }

            _connection.CompleteAcknowledgement();
            return pending;
        }
        finally
        {
            _connection.DeferAcknowledgement = false;
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _consumer.DisposeAsync();
        await _metadata.DisposeAsync();
        _shutdown.Dispose();
    }

    private sealed class Connection(ShareFetchResponse fetch, ShareAcknowledgeResponse acknowledge)
        : IKafkaConnection, IKafkaRequestWriteObserverConnection, IKafkaRequestCancellationConnection
    {
        private TaskCompletionSource<ShareAcknowledgeResponse>? _pendingAcknowledgement;
        internal bool DeferAcknowledgement
        {
            get; set;
        }
        internal int RequestCount
        {
            get; private set;
        }
        public int BrokerId => 1;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;
        public ValueTask<TResponse> SendWithWriteObservationAsync<TRequest, TResponse>(
            TRequest request, short version, Action onWriteStarted, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            onWriteStarted();
            return SendAsync<TRequest, TResponse>(request, version, token);
        }
        public ValueTask<TResponse> SendWithResponseCancellationAsync<TRequest, TResponse>(
            TRequest request, short version, KafkaRequestWriteContext context, CancellationToken token)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            context.MarkWriteStarted();
            return SendAsync<TRequest, TResponse>(request, version, context.ResponseCancellationToken);
        }
        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithWriteObservationAfterWriteAsync<TRequest, TResponse>(
            TRequest request, short version, Action onWriteStarted, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(TRequest request, short version, CancellationToken token = default)
            where TRequest : IKafkaRequest<TResponse> where TResponse : IKafkaResponse
        {
            RequestCount++;
            if (DeferAcknowledgement && request is ShareAcknowledgeRequest)
            {
                _pendingAcknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return AwaitAcknowledgementAsync<TResponse>(_pendingAcknowledgement.Task);
            }

            IKafkaResponse response = request switch
            {
                ShareFetchRequest => fetch,
                ShareAcknowledgeRequest => acknowledge,
                _ => throw new NotSupportedException(typeof(TRequest).Name)
            };
            return ValueTask.FromResult((TResponse)response);
        }

        internal void CompleteAcknowledgement()
        {
            TaskCompletionSource<ShareAcknowledgeResponse> pending = _pendingAcknowledgement
                ?? throw new InvalidOperationException("No acknowledgement is awaiting its reply.");
            _pendingAcknowledgement = null;
            pending.SetResult(acknowledge);
        }

        private static async ValueTask<TResponse> AwaitAcknowledgementAsync<TResponse>(Task<ShareAcknowledgeResponse> pending)
            where TResponse : IKafkaResponse
        {
            return (TResponse)(IKafkaResponse)await pending.ConfigureAwait(false);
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

    private sealed class Pool(Connection connection) : IConnectionPool
    {
        public ValueTask<IKafkaConnection> GetConnectionAsync(int brokerId, CancellationToken token = default)
        {
            return ValueTask.FromResult<IKafkaConnection>(connection);
        }
        public ValueTask<IKafkaConnection> GetConnectionAsync(string host, int port, CancellationToken token = default)
        {
            return ValueTask.FromResult<IKafkaConnection>(connection);
        }
        public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(int brokerId, int index, CancellationToken token = default)
        {
            return ValueTask.FromResult<IKafkaConnection>(connection);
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
