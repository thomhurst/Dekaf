using System.Diagnostics;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration.NetworkFault;

/// <summary>
/// Connection lifecycle under TCP faults: disposal during a black-holed handshake and
/// prompt failure of pipelined requests when the remote peer disconnects.
/// </summary>
[ClassDataSource<TransactionFaultKafkaContainer>(Shared = SharedType.PerTestSession)]
[Category("NetworkPartition")]
[NotInParallel("TransactionFaultKafkaContainer")]
public sealed class ConnectionSetupNetworkFaultTests(TransactionFaultKafkaContainer kafka)
{
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromMinutes(3);

    // Far longer than the bound asserted below, so only disposal can end the setup in time.
    private static readonly TimeSpan s_setupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan s_disposalBound = TimeSpan.FromSeconds(10);

    [Test]
    public async Task ConnectionDisconnect_WithMultiplePipelinedRequests_FailsEveryRequestPromptly()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        var endpoint = new Uri($"tcp://{kafka.ProducerBootstrapServers}");
        await using var connection = new KafkaConnection(endpoint.Host, endpoint.Port,
            options: new ConnectionOptions { RequestTimeout = s_setupTimeout });
        await connection.ConnectAsync(cancellationToken);
        var requests = new List<Task<ApiVersionsResponse>>();

        try
        {
            // Keep responses pending without delaying the writes. Two requests per shard
            // exercise the inline completion that removes entries during connection teardown.
            await kafka.AddTimeoutAsync(ToxiproxyLane.Producer, cancellationToken);
            for (int i = 0; i < 32; i++)
            {
                PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)connection)
                    .SendPipelinedAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                        new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                        apiVersion: 3, cancellationToken);
                requests.Add(response.AsTask());
            }

            await Assert.That(requests.All(static request => !request.IsCompleted)).IsTrue();
            await kafka.DisableLaneAsync(ToxiproxyLane.Producer, cancellationToken);
            using var failureBound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            failureBound.CancelAfter(s_disposalBound);
            foreach (Task<ApiVersionsResponse> request in requests)
            {
                KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
                    await request.WaitAsync(failureBound.Token));
                await Assert.That(exception!.IsRetriable).IsTrue();
                await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.NetworkException);
            }

            await connection.DisposeAsync().AsTask().WaitAsync(failureBound.Token);
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task AdminDisposeAsync_DuringABlackHoledHandshake_EndsTheSetupAndThePendingCallPromptly()
    {
        using var testTimeout = new CancellationTokenSource(s_testTimeout);
        CancellationToken cancellationToken = testTimeout.Token;
        using var handshakes = new ConnectionHandshakeObserver();
        using Microsoft.Extensions.Logging.ILoggerFactory loggerFactory = handshakes.CreateLoggerFactory();

        Admin.IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(kafka.ProducerBootstrapServers)
            .WithConnectionTimeout(s_setupTimeout)
            .WithConnectionTimeoutMax(s_setupTimeout)
            .WithLoggerFactory(loggerFactory)
            .Build();
        bool disposed = false;

        try
        {
            // Bootstrap metadata while the lane is healthy, so the metadata manager's own
            // initialisation (which disposal cancels separately) is out of the picture.
            _ = await admin.ListConsumerGroupsAsync(cancellationToken: cancellationToken);

            // Kill the established connection: a request through the reset toxic ends it (and any
            // reconnect) on the wire. Then black-hole the lane, so the next request needs a new
            // connection whose handshake never gets an answer.
            await kafka.AddResetPeerAsync(ToxiproxyLane.Producer, cancellationToken);
            using (var resetRequest = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                resetRequest.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    _ = await admin.ListConsumerGroupsAsync(cancellationToken: resetRequest.Token);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Expected: the connection was reset.
                }
            }

            await kafka.HealNetworkFaultsAsync(cancellationToken);
            await kafka.AddTimeoutAsync(ToxiproxyLane.Producer, cancellationToken);
            int baseline = handshakes.Handshakes;

            // No token of its own, like the admin and metadata paths that pass CancellationToken.None.
            Task<IReadOnlyList<Admin.GroupListing>> pending = admin.ListConsumerGroupsAsync(cancellationToken: CancellationToken.None).AsTask();
            await handshakes.WaitForHandshakeAfterAsync(baseline, cancellationToken);

            var stopwatch = Stopwatch.StartNew();
            await admin.DisposeAsync().AsTask().WaitAsync(s_disposalBound, cancellationToken);
            disposed = true;

            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await pending.WaitAsync(s_disposalBound, cancellationToken));

            await Assert.That(stopwatch.Elapsed).IsLessThan(s_disposalBound);
        }
        finally
        {
            await kafka.HealNetworkFaultsAsync(CancellationToken.None);
            if (!disposed)
            {
                await admin.DisposeAsync();
            }
        }
    }
}
