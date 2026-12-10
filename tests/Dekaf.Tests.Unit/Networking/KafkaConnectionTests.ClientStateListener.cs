using System.Net.Sockets;
using Dekaf.Diagnostics;
using Dekaf.Networking;
using Dekaf.Tests.Unit.Diagnostics;

namespace Dekaf.Tests.Unit.Networking;

public sealed partial class KafkaConnectionTests
{
    [Test]
    [Timeout(30_000)]
    public async Task ClientStateListener_BrokerStopsAndAnotherStarts_ReportsLossAndRecovery(
        CancellationToken cancellationToken)
    {
        var listener = new RecordingClientStateListener();
        using TcpListener broker = StartListener(out int port);
        await using ConnectionPool pool = CreateMetricsPool("client-state-test");
        pool.AttachClientStateListener(listener);
        pool.RegisterBroker(7, "127.0.0.1", port);

        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(broker, cancellationToken);
        _ = await pool.GetConnectionAsync(7, cancellationToken);
        await Assert.That(await listener.TakeAsync(1, cancellationToken)).IsEquivalentTo(["7 Connected"]);

        using (TcpClient client = await accept)
        {
            broker.Stop();
        }

        await Assert.That(await listener.TakeAsync(2, cancellationToken)).IsEquivalentTo(
            ["7 Disconnected PeerClosed", "all down"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);

        await Assert.That(async () => await pool.GetConnectionAsync(7, cancellationToken)).Throws<Exception>();
        await Assert.That(await listener.TakeAsync(1, cancellationToken)).IsEquivalentTo(["7 ConnectionFailed"]);
        await Assert.That(listener.BrokerChanges.Last().Error).IsNotNull();

        // The broker comes back at a new address.
        using TcpListener replacement = StartListener(out int replacementPort);
        pool.RegisterBroker(7, "127.0.0.1", replacementPort);
        Task<TcpClient> acceptReplacement = AcceptAndCompleteHandshakeAsync(replacement, cancellationToken);
        _ = await pool.GetConnectionAsync(7, cancellationToken);
        using TcpClient replacementClient = await acceptReplacement;

        await Assert.That(await listener.TakeAsync(2, cancellationToken)).IsEquivalentTo(
            ["7 Connected", "recovered"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(listener.BrokerChanges.Last().Port).IsEqualTo(replacementPort);
    }

    [Test]
    [Timeout(30_000)]
    public async Task ClientStateListener_IdleReapAndPoolDisposal_AreNotReportedAsBrokerLoss(
        CancellationToken cancellationToken)
    {
        var listener = new RecordingClientStateListener();
        using TcpListener broker = StartListener(out int port);
        ConnectionPool pool = CreateMetricsPool(
            "client-state-idle-test",
            new ConnectionOptions { ConnectionsMaxIdleMs = 0 });
        pool.AttachClientStateListener(listener);
        pool.RegisterBroker(1, "127.0.0.1", port);

        Task<TcpClient> accept = AcceptAndCompleteHandshakeAsync(broker, cancellationToken);
        _ = await pool.GetConnectionAsync(1, cancellationToken);
        using TcpClient client = await accept;
        await Assert.That(await pool.ReapIdleConnectionsAsync()).IsEqualTo(1);

        Task<TcpClient> acceptAgain = AcceptAndCompleteHandshakeAsync(broker, cancellationToken);
        _ = await pool.GetConnectionAsync(1, cancellationToken);
        using TcpClient clientAgain = await acceptAgain;
        await pool.DisposeAsync();

        // Disposal drained the queue: nothing reports the pool's own close as a lost broker.
        await Assert.That(listener.Drain()).IsEquivalentTo(
            ["1 Connected", "1 Disconnected Idle", "1 Connected"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ClientStateListener_SecondAttach_Throws()
    {
        await using ConnectionPool pool = CreateMetricsPool("client-state-attach-test");
        pool.AttachClientStateListener(new RecordingClientStateListener());

        await Assert.That(() => pool.AttachClientStateListener(new RecordingClientStateListener()))
            .Throws<InvalidOperationException>();
    }
}
