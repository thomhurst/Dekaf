using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Networking;

public sealed partial class KafkaConnectionTests
{
    [Test]
    [Arguments("write lock")]
    [Arguments("pending slot")]
    [Arguments("broker throttle")]
    [Timeout(10_000)]
    public async Task ResponseObservation_PreWriteWaitPreservesCallerCancellation(
        string wait, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        using var caller = new CancellationTokenSource();
        using var shutdown = new CancellationTokenSource();
        var context = new KafkaRequestWriteContext(shutdown.Token);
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

            Task<ApiVersionsResponse> send = ((IKafkaRequestCancellationConnection)connection)
                .SendWithResponseCancellationAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    3, context, caller.Token).AsTask();
            await Assert.That(send.IsCompleted).IsFalse();
            await Assert.That(context.WriteStarted).IsFalse();
            await caller.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await send);
            await Assert.That(caller.IsCancellationRequested).IsTrue();
            await Assert.That(context.WriteStarted).IsFalse();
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
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(10_000)]
    public async Task ResponseObservation_WrittenRequestUsesShutdownBudget(
        bool deadlineExpires, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
        await using var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
        await connection.ConnectAsync(cancellationToken);
        using TcpClient client = await accept;
        using var caller = new CancellationTokenSource();
        using var shutdown = new CancellationTokenSource();
        var context = new KafkaRequestWriteContext(shutdown.Token);
        Task<ApiVersionsResponse> send = ((IKafkaRequestCancellationConnection)connection)
            .SendWithResponseCancellationAsync<ApiVersionsRequest, ApiVersionsResponse>(
                new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                3, context, caller.Token).AsTask();
        byte[] request = await ReadRequestFrameAsync(client.GetStream(), cancellationToken);
        await caller.CancelAsync();
        await Assert.That(context.WriteStarted).IsTrue();
        await Assert.That(send.IsCompleted).IsFalse();
        if (deadlineExpires)
        {
            await shutdown.CancelAsync();
            OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(async () => await send);
            await Assert.That(exception!.CancellationToken).IsEqualTo(shutdown.Token);
        }
        else
        {
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4, 4));
            await client.GetStream().WriteAsync(BuildApiVersionsV3ResponseFrame(correlationId), cancellationToken);
            await Assert.That((await send).ErrorCode).IsEqualTo(ErrorCode.None);
        }

        await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(0);
    }

    /// <summary>
    /// Takes every free pending-request slot, as concurrent in-flight requests would.
    /// </summary>
    private static int HoldPendingRequestSlots(KafkaConnection connection)
    {
        MethodInfo reserve = typeof(KafkaConnection).GetMethod(
            "TryReservePendingRequestSlot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        int held = 0;
        while ((bool)reserve.Invoke(connection, [])!)
        {
            held++;
        }

        return held;
    }

    private static void ReleasePendingRequestSlots(KafkaConnection connection, int count)
    {
        MethodInfo release = typeof(KafkaConnection).GetMethod(
            "ReleasePendingRequestSlot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int i = 0; i < count; i++)
        {
            release.Invoke(connection, []);
        }
    }
}
