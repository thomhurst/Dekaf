using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Networking;

public sealed partial class KafkaConnectionTests
{
    private const string Attempts = "dekaf.broker.connection.attempts";
    private const string Disconnects = "dekaf.broker.disconnects";
    private const string RequestFailures = "dekaf.broker.request.failures";
    private const string ThrottleDuration = "dekaf.broker.throttle.duration";
    private const string Requests = "dekaf.broker.requests";
    private const string RequestDuration = "dekaf.broker.request.duration";

    [Test]
    [Timeout(30_000)]
    public async Task BrokerMetrics_BrokerStopsWhileIdle_CountsDisconnectAndFailedReconnect(
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        await using ConnectionPool pool = CreateMetricsPool(metrics.ClientId);
        pool.RegisterBroker(7, "127.0.0.1", port);

        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        _ = await pool.GetConnectionAsync(7, cancellationToken);
        using (TcpClient client = await accept)
        {
            listener.Stop();
        }

        await metrics.WaitForAsync(Disconnects, cancellationToken);
        await Assert.That(async () => await pool.GetConnectionAsync(7, cancellationToken)).Throws<Exception>();

        await Assert.That(metrics.Describe(Attempts)).IsEquivalentTo(["7", "7 transport"]);
        await Assert.That(metrics.Describe(Disconnects)).IsEquivalentTo(["7 peer_closed"]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task BrokerMetrics_BootstrapConnection_CountsForTheBrokerRegisteredAtItsEndpoint(
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        await using ConnectionPool pool = CreateMetricsPool(metrics.ClientId);

        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        _ = await pool.GetConnectionAsync("127.0.0.1", port, cancellationToken);
        pool.RegisterBroker(3, "127.0.0.1", port);
        (await accept).Dispose();
        await metrics.WaitForAsync(Disconnects, cancellationToken);

        await Assert.That(metrics.Describe(Attempts)).IsEquivalentTo(["-1"]);
        await Assert.That(metrics.Describe(Disconnects)).IsEquivalentTo(["3 peer_closed"]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task BrokerMetrics_HandshakeNeverAnswered_CountsFailedAttemptAsTimeout(
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        await using ConnectionPool pool = CreateMetricsPool(metrics.ClientId, new ConnectionOptions
        {
            ConnectionTimeout = TimeSpan.FromMilliseconds(200),
            ConnectionTimeoutMax = TimeSpan.FromMilliseconds(200)
        });
        pool.RegisterBroker(1, "127.0.0.1", port);

        await Assert.That(async () => await pool.GetConnectionAsync(1, cancellationToken)).Throws<KafkaException>();

        await Assert.That(metrics.Describe(Attempts)).IsNotEmpty();
        await Assert.That(metrics.Describe(Attempts).Distinct()).IsEquivalentTo(["1 timeout"]);
        await Assert.That(metrics.Describe(Disconnects)).IsEmpty();
    }

    // The connection's own setup deadline must be distinguishable from any other cancellation,
    // so the pool reports it as a setup timeout even when its timer fires before the pool's.
    [Test]
    [Timeout(30_000)]
    public async Task ConnectAsync_HandshakeNeverAnswered_ThrowsTimeoutException(CancellationToken cancellationToken)
    {
        using TcpListener listener = StartListener(out int port);
        await using KafkaConnection connection = CreateMetricsConnection(
            port, "setup-deadline-test", new ConnectionOptions { ConnectionTimeout = TimeSpan.FromMilliseconds(200) });

        TimeoutException? exception = await Assert.That(async () => await connection.ConnectAsync(cancellationToken))
            .Throws<TimeoutException>();

        await Assert.That(exception!.InnerException).IsAssignableTo<OperationCanceledException>();
    }

    // An attempt without error.type counts as successful, so an abandoned one must not be recorded.
    [Test]
    [Timeout(30_000)]
    public async Task BrokerMetrics_CallerCancelsConnectionAttempt_CountsNothing(CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        await using ConnectionPool pool = CreateMetricsPool(metrics.ClientId);
        pool.RegisterBroker(1, "127.0.0.1", port);
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task<IKafkaConnection> connect = pool.GetConnectionAsync(1, callerCts.Token).AsTask();
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        await callerCts.CancelAsync();
        await Assert.That(async () => await connect).Throws<OperationCanceledException>();
        await pool.DisposeAsync();

        await Assert.That(metrics.Describe(Attempts)).IsEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task BrokerMetrics_IdleReap_CountsDisconnectAsIdle(CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        await using ConnectionPool pool = CreateMetricsPool(
            metrics.ClientId,
            new ConnectionOptions { ConnectionsMaxIdleMs = 0 });
        pool.RegisterBroker(1, "127.0.0.1", port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        _ = await pool.GetConnectionAsync(1, cancellationToken);
        using TcpClient client = await accept;

        await Assert.That(await pool.ReapIdleConnectionsAsync()).IsEqualTo(1);

        await Assert.That(metrics.Describe(Disconnects)).IsEquivalentTo(["1 idle"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool.
    [NotInParallel("PipelinedApiVersionsPool")]
    public async Task BrokerMetrics_UnansweredRequest_CountsOneTimeout(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(
            port, metrics.ClientId, new ConnectionOptions { RequestTimeout = TimeSpan.FromMilliseconds(200) });
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        await Assert.That(async () => await SendApiVersionsAsync(connection, pipelined, cancellationToken))
            .Throws<Exception>();

        await Assert.That(metrics.Describe(RequestFailures)).IsEquivalentTo(["5 timeout"]);
        await Assert.That(metrics.Describe(Requests)).IsEquivalentTo(["5 ApiVersions"]);
        await Assert.That(metrics.Describe(RequestDuration)).IsEmpty();
    }

    // The handshake's own ApiVersions request belongs to the connection attempt, so only the
    // request sent afterwards is counted.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool.
    [NotInParallel("PipelinedApiVersionsPool")]
    public async Task BrokerMetrics_AnsweredRequest_CountsRequestAndRecordsBrokerDelay(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        Task send = SendApiVersionsAsync(connection, pipelined, cancellationToken);
        byte[] request = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        // The request was written before it was read here, so this delay is a lower bound.
        long received = Stopwatch.GetTimestamp();
        await Task.Delay(50, cancellationToken);
        double brokerDelay = Stopwatch.GetElapsedTime(received).TotalSeconds;
        await client.GetStream().WriteAsync(
            BuildApiVersionsV3ResponseFrame(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4))), cancellationToken);
        await send;

        await Assert.That(metrics.Describe(Requests)).IsEquivalentTo(["5 ApiVersions"]);
        await Assert.That(metrics.Describe(RequestDuration)).IsEquivalentTo(["5 ApiVersions"]);
        BrokerMetricsCapture.Sample duration = metrics.Samples.Single(static sample => sample.Instrument == RequestDuration);
        await Assert.That(duration.Value).IsGreaterThanOrEqualTo(brokerDelay);
    }

    // One queued writer takes over the lock and writes its own frame; the other's frame goes out
    // in that writer's gathered send. Neither may report its wait for the lock as broker latency.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool.
    [NotInParallel("PipelinedApiVersionsPool")]
    public async Task BrokerMetrics_RequestsQueuedBehindAWrite_ExcludeTheQueueWait(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        using var holder = new WriteLockHolder(connection, CreateFireAndForgetRequest(
            CreatePreparedBatch(CreatePayload(100, seed: 1), CompressionType.None)));
        await holder.WaitUntilHeldAsync(cancellationToken);

        Task[] sends =
        [
            SendApiVersionsAsync(connection, pipelined, cancellationToken),
            SendApiVersionsAsync(connection, pipelined, cancellationToken)
        ];
        await WaitForQueuedWritesAsync(connection, sends.Length, cancellationToken);
        await Task.Delay(500, cancellationToken);

        // Both writes start after the release, so the time since then is an upper bound.
        long released = Stopwatch.GetTimestamp();
        holder.Release();
        _ = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        foreach (Task _ in sends)
        {
            byte[] request = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
            await client.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4))), cancellationToken);
        }

        await Task.WhenAll(sends);
        double sinceRelease = Stopwatch.GetElapsedTime(released).TotalSeconds;

        await Assert.That(connection.CoalescedFrameCount).IsEqualTo(1);
        double[] durations = metrics.Samples
            .Where(static sample => sample.Instrument == RequestDuration)
            .Select(static sample => sample.Value)
            .ToArray();
        await Assert.That(durations.Length).IsEqualTo(sends.Length);
        await Assert.That(durations.Max()).IsLessThanOrEqualTo(sinceRelease);
        await Assert.That(metrics.Describe(Requests).Count(static request => request == "5 ApiVersions"))
            .IsEqualTo(sends.Length);
    }

    [Test]
    [Timeout(30_000)]
    public async Task BrokerMetrics_FireAndForgetRequest_IsCountedWithoutADuration(CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        await connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
            CreateFireAndForgetRequest(CreatePreparedBatch(CreatePayload(100, seed: 1), CompressionType.None)),
            CoalescingApiVersion,
            cancellationToken);

        await Assert.That(metrics.Describe(Requests)).IsEquivalentTo(["5 Produce"]);
        await Assert.That(metrics.Describe(RequestDuration)).IsEmpty();
    }

    [Test]
    [Arguments(false, 1)]
    [Arguments(true, 1)]
    [Arguments(false, int.MaxValue)]
    [Arguments(true, int.MaxValue)]
    [Timeout(30_000)]
    public async Task BrokerMetrics_MalformedResponseHeader_CountsOneProtocolFailure(
        bool pipelined,
        int tagSize,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        var request = new MetadataRequest();
        Task<MetadataResponse> send = pipelined
            ? connection.SendPipelinedAsync<MetadataRequest, MetadataResponse>(request, 9, cancellationToken)
            : connection.SendAsync<MetadataRequest, MetadataResponse>(request, 9, cancellationToken).AsTask();
        byte[] frame = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);

        // Declare one header tag but omit its payload. A maximal size also tests offset overflow.
        var response = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(response);
        writer.WriteInt32(BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4)));
        writer.WriteUnsignedVarInt(1);
        writer.WriteUnsignedVarInt(0);
        writer.WriteUnsignedVarInt(tagSize);
        await client.GetStream().WriteAsync(PrefixLength(response.WrittenSpan), cancellationToken);

        await Assert.That(async () => await send).Throws<MalformedProtocolDataException>();
        await Assert.That(metrics.Describe(RequestFailures)).IsEquivalentTo(["5 protocol"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool.
    [NotInParallel("PipelinedApiVersionsPool")]
    public async Task BrokerMetrics_ConnectionLostWithRequestInFlight_CountsTransportFailure(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        Task send = SendApiVersionsAsync(connection, pipelined, cancellationToken);
        _ = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        client.Close();
        await Assert.That(async () => await send).Throws<Exception>();

        await Assert.That(metrics.Describe(RequestFailures)).IsEquivalentTo(["5 transport"]);
        await Assert.That(metrics.Describe(RequestDuration)).IsEmpty();
        await Assert.That(metrics.Describe(Disconnects)).IsEquivalentTo(["5 peer_closed"]);
    }

    // The pipelined path reports a request cancelled by teardown as a timeout to its caller, so the
    // counters must look at what ended the request rather than at the exception.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool.
    [NotInParallel("PipelinedApiVersionsPool")]
    public async Task BrokerMetrics_ClientClosesWithRequestInFlight_CountsOnlyTheDisconnect(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        Task send = SendApiVersionsAsync(connection, pipelined, cancellationToken);
        _ = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        await connection.DisposeAsync();
        await Assert.That(async () => await send).Throws<Exception>();

        await Assert.That(metrics.Describe(RequestFailures)).IsEmpty();
        await Assert.That(metrics.Describe(Disconnects)).IsEquivalentTo(["5 client_close"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool.
    [NotInParallel("PipelinedApiVersionsPool")]
    public async Task BrokerMetrics_CallerCancelsRequest_CountsNothing(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task send = SendApiVersionsAsync(connection, pipelined, callerCts.Token);
        _ = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        await callerCts.CancelAsync();
        await Assert.That(async () => await send).Throws<OperationCanceledException>();

        await Assert.That(metrics.Describe(RequestFailures)).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool.
    [NotInParallel("PipelinedApiVersionsPool")]
    public async Task BrokerMetrics_ThrottledResponse_RecordsThrottleSeconds(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        Task send = SendApiVersionsAsync(connection, pipelined, cancellationToken);
        byte[] request = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        byte[] response = BuildApiVersionsV3ResponseFrame(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4)));
        // The frame ends with ThrottleTimeMs and one empty tagged-field byte.
        BinaryPrimitives.WriteInt32BigEndian(response.AsSpan(response.Length - 5), 250);
        await client.GetStream().WriteAsync(response, cancellationToken);
        await send;

        // The unthrottled handshake response records nothing.
        BrokerMetricsCapture.Sample sample = metrics.Samples.Single(static sample => sample.Instrument == ThrottleDuration);
        await Assert.That(sample.Value).IsEqualTo(0.25);
        await Assert.That(sample.BrokerId).IsEqualTo(5);
    }

    // Before version 2 the broker applies the delay itself, so the client must not wait again, but
    // the response still reports it.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool.
    [NotInParallel("PipelinedApiVersionsPool")]
    public async Task BrokerMetrics_ThrottleAppliedByBroker_RecordsThrottleSeconds(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        Task send = SendApiVersionsAsync(connection, pipelined, cancellationToken, apiVersion: 1);
        byte[] request = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        await client.GetStream().WriteAsync(BuildApiVersionsV1Response(request, throttleTimeMs: 250), cancellationToken);
        await send;

        await Assert.That(BrokerThrottlePolicy.ShouldClientThrottle(ApiKey.ApiVersions, 1)).IsFalse();
        BrokerMetricsCapture.Sample sample = metrics.Samples.Single(static sample => sample.Instrument == ThrottleDuration);
        await Assert.That(sample.Value).IsEqualTo(0.25);
    }

    // BrokerSender passes one token for its send deadline and its shutdown.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    public async Task BrokerMetrics_StalledFireAndForgetWrite_CountsTimeoutOnlyForTheDeadline(
        bool shutdown,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        await using Stream socketStream = GetPrivateField<Stream>(connection, "_stream");
        SetPrivateField(connection, "_stream", new PendingWriteStream());
        using var shutdownCts = new CancellationTokenSource();
        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
        var request = new ProduceRequest { SenderShutdownToken = shutdownCts.Token };

        Task send = connection.SendFireAndForgetWithCallerTimeoutAsync<ProduceRequest, ProduceResponse>(
            request, 9, sendCts.Token).AsTask();
        await Assert.That(send.IsCompleted).IsFalse();
        await (shutdown ? shutdownCts : sendCts).CancelAsync();

        if (shutdown)
        {
            await Assert.That(async () => await send).Throws<OperationCanceledException>();
        }
        else
        {
            await Assert.That(async () => await send).Throws<KafkaException>();
        }

        string[] expectedFailures = shutdown ? [] : ["5 timeout"];
        await Assert.That(metrics.Describe(RequestFailures)).IsEquivalentTo(expectedFailures);
    }

    [Test]
    [Arguments(false, "5 timeout")]
    [Arguments(true, "5 client_close")]
    [Timeout(30_000)]
    public async Task BrokerMetrics_StalledBorrowedWrite_ReportsWhatEndedTheConnection(
        bool shutdown,
        string expectedDisconnect,
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdownCts = new CancellationTokenSource();
        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
        await (shutdown ? shutdownCts : sendCts).CancelAsync();

        Task wait = InvokeAwaitBorrowedFrameWriteAsync(
            connection, write.Task, callerOwnsTimeout: true, sendCts.Token, shutdownCts.Token).AsTask();
        await metrics.WaitForAsync(Disconnects, cancellationToken);
        write.SetResult();
        await Assert.That(async () => await wait).Throws<Exception>();

        await Assert.That(metrics.Describe(Disconnects)).IsEquivalentTo([expectedDisconnect]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task BrokerMetrics_RejectedReauthentication_CountsAuthenticationFailure(
        CancellationToken cancellationToken)
    {
        using var metrics = new BrokerMetricsCapture();
        using TcpListener listener = StartListener(out int port);
        Task<TcpClient> accept = Task.Run(async () =>
        {
            TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
            await AnswerSaslExchangeAsync(client.GetStream(), ErrorCode.None, cancellationToken);
            byte[] request = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
            await client.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4))),
                cancellationToken);
            return client;
        }, cancellationToken);
        await using KafkaConnection connection = CreateMetricsConnection(port, metrics.ClientId, new ConnectionOptions
        {
            SaslMechanism = SaslMechanism.Plain,
            SaslUsername = "user",
            SaslPassword = "password"
        });
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;

        Task reauthentication = connection.PerformReauthenticationAsync();
        await AnswerSaslExchangeAsync(client.GetStream(), ErrorCode.SaslAuthenticationFailed, cancellationToken);
        await Assert.That(async () => await reauthentication).Throws<AuthenticationException>();

        await Assert.That(metrics.Describe(RequestFailures)).IsEquivalentTo(["5 authentication"]);
        await Assert.That(metrics.Describe(Disconnects)).IsEquivalentTo(["5 authentication"]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task BrokerMetrics_ThrowingListener_DoesNotBreakTheConnection(CancellationToken cancellationToken)
    {
        string clientId = $"throwing-{Guid.NewGuid():N}";
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName
                    && instrument.Name.StartsWith("dekaf.broker.", StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (BrokerMetricsCapture.HasClientId(tags, clientId))
            {
                throw new InvalidOperationException("listener failure");
            }
        });
        listener.Start();
        using TcpListener server = StartListener(out int port);
        await using ConnectionPool pool = CreateMetricsPool(clientId);
        pool.RegisterBroker(1, "127.0.0.1", port);

        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(server, cancellationToken);
        IKafkaConnection connection = await pool.GetConnectionAsync(1, cancellationToken);
        using TcpClient client = await accept;

        await Assert.That(connection.IsConnected).IsTrue();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task BrokerMetrics_RequestInstruments_AllocateNothingPerRequest()
    {
        using var listener = new MeterListener();
        listener.SetMeasurementEventCallback<long>(static (_, _, _, _) =>
        {
        });
        listener.SetMeasurementEventCallback<double>(static (_, _, _, _) =>
        {
        });
        listener.EnableMeasurementEvents(BrokerMetrics.Requests);
        listener.EnableMeasurementEvents(BrokerMetrics.RequestDuration);

        // The first calls create the cached tag values. Other tests' listeners also run inline on
        // this thread and may allocate, so take the smallest of many measurements.
        long requestBytes = long.MaxValue;
        long durationBytes = long.MaxValue;
        for (int i = 0; i < 1_000; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            BrokerMetrics.RecordRequest(5, "client", ApiKey.Produce);
            long between = GC.GetAllocatedBytesForCurrentThread();
            BrokerMetrics.RecordRequestDuration(5, "client", ApiKey.Produce, 0.001);
            long after = GC.GetAllocatedBytesForCurrentThread();
            requestBytes = Math.Min(requestBytes, between - before);
            durationBytes = Math.Min(durationBytes, after - between);
        }

        await Assert.That(requestBytes).IsEqualTo(0);
        await Assert.That(durationBytes).IsEqualTo(0);
    }

    [Test]
    public async Task BrokerMetrics_Classification_MapsFailuresToBoundedErrorTypes()
    {
        await Assert.That(BrokerMetrics.ClassifyConnectionFailure(new AuthenticationException("rejected")))
            .IsEqualTo("authentication");
        await Assert.That(BrokerMetrics.ClassifyConnectionFailure(new DnsResolutionException("host", 9092)))
            .IsEqualTo("dns");
        await Assert.That(BrokerMetrics.ClassifyConnectionFailure(new BrokerVersionException("old")))
            .IsEqualTo("unsupported_version");
        await Assert.That(BrokerMetrics.ClassifyConnectionFailure(
                new InvalidOperationException("wrapper", new SocketException((int)SocketError.ConnectionRefused))))
            .IsEqualTo("transport");
        await Assert.That(BrokerMetrics.ClassifyConnectionFailure(new InvalidOperationException("local")))
            .IsEqualTo("_OTHER");

        await Assert.That(BrokerMetrics.ClassifyRequestFailure(
                new MalformedProtocolDataException("bad"), DisconnectReason.None))
            .IsEqualTo("protocol");
        await Assert.That(BrokerMetrics.ClassifyRequestFailure(
                new ObjectDisposedException("connection"), DisconnectReason.IoError))
            .IsEqualTo("transport");
        await Assert.That(BrokerMetrics.ClassifyRequestFailure(
                new InvalidOperationException("local"), DisconnectReason.None))
            .IsNull();
    }

    private static TcpListener StartListener(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    private static ConnectionPool CreateMetricsPool(string clientId, ConnectionOptions? options = null)
    {
        return new(
            clientId,
            options,
            loggerFactory: null,
            connectionsPerBroker: 1,
            responseBufferPool: ResponseBufferPool.Default,
            startIdleConnectionReaper: false);
    }

    private static KafkaConnection CreateMetricsConnection(
        int port,
        string clientId,
        ConnectionOptions? options = null)
    {
        return new(5, "127.0.0.1", port, clientId, options);
    }

    private static async Task SendApiVersionsAsync(
        KafkaConnection connection,
        bool pipelined,
        CancellationToken cancellationToken,
        short apiVersion = 3)
    {
        var request = new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" };
        if (pipelined)
        {
            _ = await connection.SendPipelinedAsync<ApiVersionsRequest, ApiVersionsResponse>(request, apiVersion, cancellationToken);
            return;
        }

        _ = await connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(request, apiVersion, cancellationToken);
    }

    private static async Task AnswerSaslExchangeAsync(
        NetworkStream stream,
        ErrorCode authenticateError,
        CancellationToken cancellationToken)
    {
        byte[] handshake = await ReadRequestFrameAsync(stream, cancellationToken);
        await stream.WriteAsync(BuildSaslHandshakeResponse(handshake), cancellationToken);
        byte[] authenticate = await ReadRequestFrameAsync(stream, cancellationToken);
        await stream.WriteAsync(BuildSaslAuthenticateResponse(authenticate, authenticateError), cancellationToken);
    }

    private static byte[] BuildApiVersionsV1Response(byte[] request, int throttleTimeMs)
    {
        var body = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(body);
        writer.WriteInt32(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4)));
        writer.WriteInt16((short)ErrorCode.None);
        writer.WriteInt32(0);
        writer.WriteInt32(throttleTimeMs);
        return PrefixLength(body.WrittenSpan);
    }

    private static byte[] BuildSaslHandshakeResponse(byte[] request)
    {
        var body = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(body);
        writer.WriteInt32(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4)));
        writer.WriteInt16((short)ErrorCode.None);
        writer.WriteInt32(1);
        writer.WriteString("PLAIN");
        return PrefixLength(body.WrittenSpan);
    }

    private static byte[] BuildSaslAuthenticateResponse(byte[] request, ErrorCode errorCode)
    {
        var body = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(body);
        writer.WriteInt32(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4)));
        writer.WriteEmptyTaggedFields();
        writer.WriteInt16((short)errorCode);
        writer.WriteCompactNullableString(null);
        writer.WriteUnsignedVarInt(1);
        writer.WriteInt64(0);
        writer.WriteEmptyTaggedFields();
        return PrefixLength(body.WrittenSpan);
    }

    private static byte[] PrefixLength(ReadOnlySpan<byte> body)
    {
        byte[] frame = new byte[sizeof(int) + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame.AsSpan(sizeof(int)));
        return frame;
    }

    /// <summary>Captures the broker instruments of one client, so parallel tests do not interfere.</summary>
    private sealed class BrokerMetricsCapture : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly SemaphoreSlim _recorded = new(0);

        public BrokerMetricsCapture()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (instrument.Meter.Name == DekafDiagnostics.MeterName
                        && instrument.Name.StartsWith("dekaf.broker.", StringComparison.Ordinal))
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.Start();
        }

        public string ClientId
        {
            get;
        } = $"broker-metrics-{Guid.NewGuid():N}";

        public ConcurrentQueue<Sample> Samples
        {
            get;
        } = new();

        public static bool HasClientId(ReadOnlySpan<KeyValuePair<string, object?>> tags, string clientId)
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == DekafDiagnostics.MessagingClientId && Equals(tag.Value, clientId))
                {
                    return true;
                }
            }

            return false;
        }

        public string[] Describe(string instrument)
        {
            return Samples
                .Where(sample => sample.Instrument == instrument)
                .Select(static sample => $"{sample.BrokerId} {sample.Detail}".TrimEnd())
                .ToArray();
        }

        public async Task WaitForAsync(string instrument, CancellationToken cancellationToken)
        {
            while (Samples.All(sample => sample.Instrument != instrument))
            {
                await _recorded.WaitAsync(cancellationToken);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            _recorded.Dispose();
        }

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (!HasClientId(tags, ClientId))
            {
                return;
            }

            object? brokerId = null;
            object? detail = null;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == DekafDiagnostics.DekafBrokerId)
                {
                    brokerId = tag.Value;
                }
                else if (tag.Key is BrokerMetrics.DisconnectReasonTag or DekafDiagnostics.ErrorType or "dekaf.api.key")
                {
                    detail = tag.Value;
                }
            }

            Samples.Enqueue(new Sample(instrument.Name, value, brokerId, detail));
            _recorded.Release();
        }

        public sealed record Sample(string Instrument, double Value, object? BrokerId, object? Detail);
    }
}
