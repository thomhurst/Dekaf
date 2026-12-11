using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Unit.Networking;

public sealed partial class KafkaConnectionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool whose count other tests assert.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task SharedControlObservation_KeepsCollectorsUntilTheirResponsesComplete(
        bool pipelined, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(1, IPAddress.Loopback.ToString(), port);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        var firstCollector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        var secondCollector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        int writes = 0;
        Action writeStarted = () => Interlocked.Increment(ref writes);
        Task<ApiVersionsResponse> first;
        Task<ApiVersionsResponse> second;
        if (pipelined)
        {
            PipelinedResponse<ApiVersionsResponse> pending = await connection.SendPipelinedWithTelemetryAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                TelemetryControlRequest(), 3, firstCollector, writeStarted, cancellationToken);
            first = pending.AsValueTask().AsTask();
            // The first observation's pooled state is now reusable, while its response is pending.
            pending = await connection.SendPipelinedWithTelemetryAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                TelemetryControlRequest(), 3, secondCollector, writeStarted, cancellationToken);
            second = pending.AsValueTask().AsTask();
        }
        else
        {
            first = connection.SendWithTelemetryAsync<ApiVersionsRequest, ApiVersionsResponse>(
                TelemetryControlRequest(), 3, firstCollector, writeStarted, cancellationToken).AsTask();
            second = connection.SendWithTelemetryAsync<ApiVersionsRequest, ApiVersionsResponse>(
                TelemetryControlRequest(), 3, secondCollector, writeStarted, cancellationToken).AsTask();
        }

        for (int i = 0; i < 2; i++)
        {
            byte[] frame = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4, 4));
            await client.GetStream().WriteAsync(BuildApiVersionsV3ResponseFrame(correlationId), cancellationToken);
        }

        await Assert.That((await first).ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That((await second).ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(writes).IsEqualTo(2);

        var subscription = new ClientTelemetrySubscription(Guid.NewGuid(), 1, 0, 1000, 1024,
            true, [ClientTelemetryMetricNames.ProducerNodeRequestLatencyAvg]);
        foreach (ClientTelemetryMetricCollector collector in new[] { firstCollector, secondCollector })
        {
            IReadOnlyList<ClientTelemetryMetric> metrics = collector.Collect(subscription).Metrics;
            await Assert.That(metrics.Count).IsEqualTo(1);
            await Assert.That(metrics[0].Attributes.Single(attribute => attribute.Name == "node_id").Value).IsEqualTo("1");
            await Assert.That(collector.Collect(subscription).Metrics.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments("write lock", false)]
    [Arguments("pending slot", false)]
    [Arguments("broker throttle", false)]
    [Arguments("write lock", true)]
    [Arguments("pending slot", true)]
    [Arguments("broker throttle", true)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool whose count other tests assert.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task SharedControlObservation_PreWriteCancellationPreservesCallbacksAndPendingSlots(
        string wait, bool pipelined, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(1, IPAddress.Loopback.ToString(), port);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        using var caller = new CancellationTokenSource();
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        int writes = 0;
        Action writeStarted = () => Interlocked.Increment(ref writes);
        SemaphoreSlim? held = null;
        int heldCount = 0;
        int heldSlots = 0;
        try
        {
            if (wait == "broker throttle")
            {
                GetPrivateField<BrokerThrottleState>(connection, "_brokerThrottleState").Observe(60_000);
            }
            else if (wait == "write lock")
            {
                held = GetPrivateField<SemaphoreSlim>(connection, "_writeLock");
                while (held.Wait(0, cancellationToken))
                {
                    heldCount++;
                }
            }
            else
            {
                heldSlots = HoldPendingRequestSlots(connection);
            }

            Task send = pipelined
                ? connection.SendPipelinedWithTelemetryAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    TelemetryControlRequest(), 3, collector, writeStarted, caller.Token).AsTask()
                : connection.SendWithTelemetryAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    TelemetryControlRequest(), 3, collector, writeStarted, caller.Token).AsTask();
            await Assert.That(send.IsCompleted).IsFalse();
            await caller.CancelAsync();
            OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(async () => await send);
            await Assert.That(exception!.CancellationToken.IsCancellationRequested).IsTrue();
            await Assert.That(writes).IsEqualTo(0);
            await Assert.That(client.GetStream().DataAvailable).IsFalse();
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(heldSlots);
        }
        finally
        {
            if (heldCount != 0)
            {
                held!.Release(heldCount);
            }

            ReleasePendingRequestSlots(connection, heldSlots);
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task ResponseCancellationAfterWrite_RecordsTelemetryAndStopsOnlyTheResponseWait(
        CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(1, IPAddress.Loopback.ToString(), port);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer);
        using var responseCancellation = new CancellationTokenSource();

        // Answered: the shared collector records the request's latency.
        var answeredContext = new KafkaRequestWriteContext(responseCancellation.Token);
        Task<ApiVersionsResponse> answered = connection.SendWithResponseCancellationAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
            TelemetryControlRequest(), 3, collector, answeredContext, cancellationToken).AsTask();
        byte[] frame = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        await client.GetStream().WriteAsync(
            BuildApiVersionsV3ResponseFrame(BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4, 4))),
            cancellationToken);
        await Assert.That((await answered).ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(answeredContext.WriteStarted).IsTrue();
        var subscription = new ClientTelemetrySubscription(Guid.NewGuid(), 1, 0, 1000, 1024,
            true, [ClientTelemetryMetricNames.ConsumerNodeRequestLatencyAvg]);
        await Assert.That(collector.Collect(subscription).Metrics.Count).IsEqualTo(1);

        // Unanswered: once written, the response token (not the send token) ends the wait.
        var unansweredContext = new KafkaRequestWriteContext(responseCancellation.Token);
        Task<ApiVersionsResponse> unanswered = connection.SendWithResponseCancellationAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
            TelemetryControlRequest(), 3, collector, unansweredContext, cancellationToken).AsTask();
        await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        await Assert.That(unansweredContext.WriteStarted).IsTrue();
        await responseCancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await unanswered);
        await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(0);

        // Already cancelled response token: the frame is still written in full, then the wait ends.
        var cancelledContext = new KafkaRequestWriteContext(responseCancellation.Token);
        Task<ApiVersionsResponse> cancelled = connection.SendWithResponseCancellationAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
            TelemetryControlRequest(), 3, collector, cancelledContext, cancellationToken).AsTask();
        await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelled);
        await Assert.That(cancelledContext.WriteStarted).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task UnsubscribedRequestLatency_IsNotRecordedWhenSubscriptionArrivesBeforeTheResponse(
        bool pipelined, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(1, IPAddress.Loopback.ToString(), port);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.Subscribe([], deltaTemporality: true);
        string[] latency = [ClientTelemetryMetricNames.ProducerNodeRequestLatencyMax];
        var subscription = new ClientTelemetrySubscription(Guid.NewGuid(), 1, 0, 1000, 1024, true, latency);
        int writes = 0;
        Action writeStarted = () => Interlocked.Increment(ref writes);

        // Sent while nothing reads node latency: no start timestamp, so a subscription that
        // arrives before the response must not turn the missing start into a latency sample.
        Task<ApiVersionsResponse> unsubscribed = SendAsync();
        int correlationId = await ReadCorrelationIdAsync();
        collector.Subscribe(latency, deltaTemporality: true);
        await RespondAsync(correlationId);
        await Assert.That((await unsubscribed).ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(collector.Collect(subscription).Metrics.Count).IsEqualTo(0);

        Task<ApiVersionsResponse> subscribed = SendAsync();
        await RespondAsync(await ReadCorrelationIdAsync());
        await Assert.That((await subscribed).ErrorCode).IsEqualTo(ErrorCode.None);
        IReadOnlyList<ClientTelemetryMetric> metrics = collector.Collect(subscription).Metrics;
        await Assert.That(metrics.Count).IsEqualTo(1);
        await Assert.That(metrics[0].Value).IsLessThan(10_000d);

        async Task<ApiVersionsResponse> SendAsync()
        {
            return pipelined
                ? await (await connection.SendPipelinedWithTelemetryAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    TelemetryControlRequest(), 3, collector, writeStarted, cancellationToken)).AsValueTask()
                : await connection.SendWithTelemetryAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    TelemetryControlRequest(), 3, collector, writeStarted, cancellationToken);
        }

        async Task<int> ReadCorrelationIdAsync()
        {
            byte[] frame = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
            return BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4, 4));
        }

        async Task RespondAsync(int id)
        {
            await client.GetStream().WriteAsync(BuildApiVersionsV3ResponseFrame(id), cancellationToken);
        }
    }

    private static ApiVersionsRequest TelemetryControlRequest()
    {
        return new()
        {
            ClientSoftwareName = "test",
            ClientSoftwareVersion = "1.0"
        };
    }
}
