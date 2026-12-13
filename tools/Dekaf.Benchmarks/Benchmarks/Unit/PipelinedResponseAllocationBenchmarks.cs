using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.Linq.Expressions;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Telemetry;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Measures one small pipelined request/response round trip. The public baseline retains
/// its compatibility <see cref="Task{TResult}"/> adapter; the producer path consumes the
/// pooled response source directly, with and without a cancelable caller token.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 3)]
public class PipelinedResponseAllocationBenchmarks
{
    private KafkaProducer<string, string>? _producer;
    private Func<CancellationToken, ValueTask<bool>> _poll = null!;
    private TcpListener _listener = null!;
    private TcpClient _serverClient = null!;
    private KafkaConnection _connection = null!;
    private MeterListener? _metricsListener;
    private CancellationTokenSource _serverCancellation = null!;
    private Task _serverTask = null!;
    private ApiVersionsRequest _ordinaryRequest = null!;
    private Func<ApiVersionsRequest, short, CancellationToken, ValueTask<ApiVersionsResponse>> _sendObserved = null!;
    private Func<ApiVersionsRequest, short, CancellationToken, ValueTask<ApiVersionsResponse>> _sendObservedAfterWrite = null!;

    private static readonly Action s_writeStarted = static () =>
    {
    };
    private ClientTelemetryMetricCollector _telemetryCollector = null!;
    private TelemetrySender _sendTelemetry = null!;
    private PipelinedTelemetrySender _sendPipelinedTelemetry = null!;

    private delegate ValueTask<ApiVersionsResponse> TelemetrySender(ApiVersionsRequest request,
        short version, ClientTelemetryMetricCollector collector, Action callback, CancellationToken cancellationToken);

    private delegate ValueTask<PipelinedResponse<ApiVersionsResponse>> PipelinedTelemetrySender(ApiVersionsRequest request,
        short version, ClientTelemetryMetricCollector collector, Action callback, CancellationToken cancellationToken);

    /// <summary>Listens to the per-broker request instruments, as a metrics exporter does.</summary>
    [GlobalSetup(Targets = [nameof(OrdinaryRequestWithMetrics), nameof(PooledProducerPathWithMetrics)])]
    public Task SetupWithMetrics()
    {
        _metricsListener = new MeterListener
        {
            InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Dekaf"
                    && instrument.Name.StartsWith("dekaf.broker.request", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        _metricsListener.SetMeasurementEventCallback<long>(static (_, _, _, _) =>
        {
        });
        _metricsListener.SetMeasurementEventCallback<double>(static (_, _, _, _) =>
        {
        });
        _metricsListener.Start();
        return Setup();
    }

    [GlobalSetup(Target = nameof(TransactionCompletionPoll))]
    public async Task SetupCompletionPoll()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        string host = IPAddress.Loopback.ToString();
        _producer = new KafkaProducer<string, string>(
            new ProducerOptions { BootstrapServers = [$"{host}:{port}"], TransactionalId = "benchmark" },
            Serializers.String, Serializers.String);

        // Bind once on both revisions. Keep the real lease, negotiation, request and response path.
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Type type = _producer.GetType();
        var pool = (ConnectionPool)type.GetField("_connectionPool", Flags)!.GetValue(_producer)!;
        pool.RegisterBroker(1, host, port);
        type.GetField("_transactionCoordinatorId", Flags)!.SetValue(_producer, 1);
        _poll = type.GetMethod("IsPreviousTransactionCompleteAsync", Flags)!
            .CreateDelegate<Func<CancellationToken, ValueTask<bool>>>(_producer);

        ValueTask<IKafkaConnection> connect = pool.GetConnectionAsync(1);
        _serverClient = await _listener.AcceptTcpClientAsync();
        _serverCancellation = new CancellationTokenSource();
        _serverTask = RunServerAsync(_serverClient.GetStream(), _serverCancellation.Token, transactionPoll: true);
        await connect;
        if (await TransactionCompletionPoll())
        {
            throw new InvalidOperationException("The coordinator should still be preparing the commit.");
        }
    }

    [Benchmark]
    public ValueTask<bool> TransactionCompletionPoll()
    {
        return _poll(_serverCancellation.Token);
    }

    [GlobalSetup]
    public async Task Setup()
    {
        _ordinaryRequest = CreateRequest();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Task<TcpClient> acceptTask = _listener.AcceptTcpClientAsync();
        _connection = new KafkaConnection(1, IPAddress.Loopback.ToString(), port);
        ValueTask connectTask = _connection.ConnectAsync();
        _serverClient = await acceptTask.ConfigureAwait(false);
        _serverCancellation = new CancellationTokenSource();
        _serverTask = RunServerAsync(_serverClient.GetStream(), _serverCancellation.Token);
        await connectTask.ConfigureAwait(false);
        _sendObserved = CreateObservedSender();
        _sendObservedAfterWrite = CreateObservedAfterWriteSender();
        _telemetryCollector = new(ClientTelemetryClientRole.Producer);
        _telemetryCollector.RecordRequestLatency(1, TimeSpan.FromMilliseconds(1));
        _sendTelemetry = CreateTelemetrySender();
        _sendPipelinedTelemetry = CreatePipelinedTelemetrySender();
    }

    private Func<ApiVersionsRequest, short, CancellationToken, ValueTask<ApiVersionsResponse>> CreateObservedSender()
    {
        // Bind outside measurement so the same fixture source builds against the baseline,
        // whose ordinary SendAsync has one cancellation token for the whole request.
        Assembly assembly = typeof(KafkaConnection).Assembly;
        Type? capability = assembly.GetType("Dekaf.Networking.IKafkaRequestCancellationConnection");
        Type? contextType = assembly.GetType("Dekaf.Networking.KafkaRequestWriteContext");
        if (capability is null || contextType is null)
        {
            return _connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>;
        }

        object context = Activator.CreateInstance(contextType, BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [_serverCancellation.Token], culture: null)!;
        MethodInfo method = capability.GetMethod("SendWithResponseCancellationAsync")!
            .MakeGenericMethod(typeof(ApiVersionsRequest), typeof(ApiVersionsResponse));
        ParameterExpression request = Expression.Parameter(typeof(ApiVersionsRequest));
        ParameterExpression version = Expression.Parameter(typeof(short));
        ParameterExpression token = Expression.Parameter(typeof(CancellationToken));
        return Expression.Lambda<Func<ApiVersionsRequest, short, CancellationToken, ValueTask<ApiVersionsResponse>>>(
            Expression.Call(Expression.Convert(Expression.Constant(_connection), capability), method,
                request, version, Expression.Constant(context, contextType), token),
            request, version, token).Compile();
    }

    private Func<ApiVersionsRequest, short, CancellationToken, ValueTask<ApiVersionsResponse>> CreateObservedAfterWriteSender()
    {
        // The close-leave send: the caller's token bounds the frame write, the context's token
        // only the response wait. A baseline without it measures the response-cancellation send.
        Type? contextType = typeof(KafkaConnection).Assembly.GetType("Dekaf.Networking.KafkaRequestWriteContext");
        MethodInfo? method = typeof(KafkaConnection).GetMethod("SendWithResponseCancellationAfterWriteAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (method is null || contextType is null)
        {
            return _sendObserved;
        }

        object context = Activator.CreateInstance(contextType, BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [_serverCancellation.Token], culture: null)!;
        ParameterExpression request = Expression.Parameter(typeof(ApiVersionsRequest));
        ParameterExpression version = Expression.Parameter(typeof(short));
        ParameterExpression token = Expression.Parameter(typeof(CancellationToken));
        return Expression.Lambda<Func<ApiVersionsRequest, short, CancellationToken, ValueTask<ApiVersionsResponse>>>(
            Expression.Call(Expression.Constant(_connection),
                method.MakeGenericMethod(typeof(ApiVersionsRequest), typeof(ApiVersionsResponse)),
                request, version, Expression.Constant(null, typeof(ClientTelemetryMetricCollector)),
                Expression.Constant(context, contextType), token),
            request, version, token).Compile();
    }

    private TelemetrySender CreateTelemetrySender()
    {
        // Bind once so this fixture also compiles against the pre-attribution baseline.
        MethodInfo? method = typeof(KafkaConnection).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .SingleOrDefault(candidate => candidate.Name == "SendWithTelemetryAsync" && candidate.GetParameters().Length == 5);
        if (method is null)
        {
            return (request, version, _, callback, token) =>
                ((IKafkaRequestWriteObserverConnection)_connection).SendWithWriteObservationAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    request, version, callback, token);
        }

        return method.MakeGenericMethod(typeof(ApiVersionsRequest), typeof(ApiVersionsResponse))
            .CreateDelegate<TelemetrySender>(_connection);
    }

    private PipelinedTelemetrySender CreatePipelinedTelemetrySender()
    {
        MethodInfo? method = typeof(KafkaConnection).GetMethod("SendPipelinedWithTelemetryAfterWriteAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (method is null)
        {
            return (request, version, _, callback, token) =>
                ((IKafkaRequestWriteObserverConnection)_connection).SendPipelinedWithWriteObservationAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    request, version, callback, token);
        }

        return method.MakeGenericMethod(typeof(ApiVersionsRequest), typeof(ApiVersionsResponse))
            .CreateDelegate<PipelinedTelemetrySender>(_connection);
    }

    [Benchmark]
    public async ValueTask<ErrorCode> SharedObservedControlRequest()
    {
        ApiVersionsResponse response = await _sendTelemetry(CreateRequest(), 3, _telemetryCollector, s_writeStarted, CancellationToken.None);
        return response.ErrorCode;
    }

    [Benchmark]
    public async ValueTask<ErrorCode> SharedPipelinedControlRequest()
    {
        PipelinedResponse<ApiVersionsResponse> pending = await _sendPipelinedTelemetry(CreateRequest(), 3, _telemetryCollector, s_writeStarted, CancellationToken.None);
        ApiVersionsResponse response = await pending.AsValueTask();
        return response.ErrorCode;
    }

    [Benchmark]
    public async ValueTask<ErrorCode> OrdinaryRequest()
    {
        ApiVersionsResponse response = await _connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(CreateRequest(), 3);
        return response.ErrorCode;
    }

    [Benchmark]
    public async ValueTask<ErrorCode> OrdinaryRequestReusableInput()
    {
        ApiVersionsResponse response = await _connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(_ordinaryRequest, 3);
        return response.ErrorCode;
    }

    /// <summary>
    /// The ordinary send with a cancelable caller token that never fires, as the consumer passes
    /// its lifetime token on every fetch. Covers the connection-owned response deadline.
    /// </summary>
    [Benchmark]
    public async ValueTask<ErrorCode> OrdinaryRequestCancelableToken()
    {
        ApiVersionsResponse response = await _connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
            CreateRequest(), 3, _serverCancellation.Token);
        return response.ErrorCode;
    }

    [Benchmark]
    public async ValueTask<ErrorCode> ObservedRequest()
    {
        ApiVersionsResponse response = await _sendObserved(CreateRequest(), 3, CancellationToken.None);
        return response.ErrorCode;
    }

    [Benchmark]
    public async ValueTask<ErrorCode> ObservedAfterWriteRequest()
    {
        ApiVersionsResponse response = await _sendObservedAfterWrite(CreateRequest(), 3, CancellationToken.None);
        return response.ErrorCode;
    }

    [Benchmark(Baseline = true)]
    public async Task<ErrorCode> PublicTaskAdapter()
    {
        ApiVersionsResponse response = await _connection.SendPipelinedAsync<ApiVersionsRequest, ApiVersionsResponse>(
            CreateRequest(),
            apiVersion: 3).ConfigureAwait(false);
        return response.ErrorCode;
    }

    [Benchmark]
    public async ValueTask<ErrorCode> PooledProducerPath()
    {
        PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)_connection)
            .SendPipelinedAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                CreateRequest(),
                apiVersion: 3).ConfigureAwait(false);
        ApiVersionsResponse parsed = await response.AsValueTask().ConfigureAwait(false);
        return parsed.ErrorCode;
    }

    /// <summary>
    /// The producer path with a cancelable caller token that never fires, as the producer and
    /// consumer pass their lifetime tokens. Covers the per-request caller registration and the
    /// connection-owned request timeout.
    /// </summary>
    [Benchmark]
    public async ValueTask<ErrorCode> PooledProducerPathCancelableToken()
    {
        PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)_connection)
            .SendPipelinedAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                CreateRequest(),
                apiVersion: 3,
                _serverCancellation.Token).ConfigureAwait(false);
        ApiVersionsResponse parsed = await response.AsValueTask().ConfigureAwait(false);
        return parsed.ErrorCode;
    }

    // The two metrics cases repeat the bodies of their counterparts: forwarding to them would add
    // the allocation of a wrapped task to the result.
    [Benchmark]
    public async ValueTask<ErrorCode> OrdinaryRequestWithMetrics()
    {
        ApiVersionsResponse response = await _connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(CreateRequest(), 3);
        return response.ErrorCode;
    }

    [Benchmark]
    public async ValueTask<ErrorCode> PooledProducerPathWithMetrics()
    {
        PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)_connection)
            .SendPipelinedAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                CreateRequest(),
                apiVersion: 3).ConfigureAwait(false);
        ApiVersionsResponse parsed = await response.AsValueTask().ConfigureAwait(false);
        return parsed.ErrorCode;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _metricsListener?.Dispose();
        await _serverCancellation.CancelAsync().ConfigureAwait(false);
        if (_producer is not null)
        {
            await _producer.DisposeAsync();
        }
        else
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }

        try
        {
            await _serverTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _serverClient.Dispose();
        _listener.Stop();
        _serverCancellation.Dispose();
    }

    private static ApiVersionsRequest CreateRequest()
    {
        return new()
        {
            ClientSoftwareName = "benchmark",
            ClientSoftwareVersion = "1.0"
        };
    }

    private static async Task RunServerAsync(NetworkStream stream, CancellationToken cancellationToken, bool transactionPoll = false)
    {
        byte[] lengthBuffer = new byte[4];
        while (!cancellationToken.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(lengthBuffer, cancellationToken).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32BigEndian(lengthBuffer);
            byte[] request = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await stream.ReadExactlyAsync(request.AsMemory(0, length), cancellationToken)
                    .ConfigureAwait(false);
                int correlationId = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4, 4));
                byte[] response = transactionPoll && BinaryPrimitives.ReadInt16BigEndian(request) == (short)ApiKey.DescribeTransactions
                    ? BuildPollResponse(correlationId)
                    : BuildResponseFrame(correlationId, transactionPoll);
                await stream.WriteAsync(response, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(request);
            }
        }
    }

    private static byte[] BuildPollResponse(int correlationId)
    {
        var body = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(body);
        writer.WriteEmptyTaggedFields(); // Flexible response header.
        writer.WriteInt32(0);
        writer.WriteUnsignedVarInt(2);
        writer.WriteInt16(0);
        writer.WriteCompactString("benchmark");
        writer.WriteCompactString("PrepareCommit");
        writer.WriteInt32(60000);
        writer.WriteInt64(1);
        writer.WriteInt64(1);
        writer.WriteInt16(0);
        writer.WriteUnsignedVarInt(1); // Empty topics.
        writer.WriteEmptyTaggedFields();
        writer.WriteEmptyTaggedFields();
        return Frame(correlationId, body);
    }

    private static byte[] BuildResponseFrame(int correlationId, bool transactionPoll)
    {
        var bodyBuffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(bodyBuffer);
        writer.WriteInt16(0);
        writer.WriteUnsignedVarInt(transactionPoll ? 3 : 2);
        if (transactionPoll)
        {
            writer.WriteInt16((short)ApiKey.DescribeTransactions);
            writer.WriteInt16(0);
            writer.WriteInt16(0);
            writer.WriteEmptyTaggedFields();
        }

        writer.WriteInt16((short)ApiKey.ApiVersions);
        writer.WriteInt16(0);
        writer.WriteInt16(3);
        writer.WriteEmptyTaggedFields();
        writer.WriteInt32(0);
        writer.WriteEmptyTaggedFields();

        return Frame(correlationId, bodyBuffer);
    }

    private static byte[] Frame(int correlationId, ArrayBufferWriter<byte> bodyBuffer)
    {
        byte[] frame = new byte[8 + bodyBuffer.WrittenCount];
        BinaryPrimitives.WriteInt32BigEndian(frame, frame.Length - 4);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), correlationId);
        bodyBuffer.WrittenSpan.CopyTo(frame.AsSpan(8));
        return frame;
    }
}
