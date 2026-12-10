using System.Net.Sockets;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Diagnostics;

public sealed class ClientStateNotifierTests
{
    private const string Host = "broker";

    [Test]
    public async Task BrokerLosesItsLastConnection_ReportsDisconnectAndAllBrokersDown_ThenRecovery(
        CancellationToken cancellationToken)
    {
        var listener = new RecordingClientStateListener();
        await using var notifier = new ClientStateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionOpened(2, Host, 9093);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.IoError);
        notifier.OnConnectionClosed(2, Host, 9093, DisconnectReason.PeerClosed);
        notifier.OnConnectionOpened(1, Host, 9092);

        await Assert.That(await listener.TakeAsync(7, cancellationToken)).IsEquivalentTo(
            [
                "1 Connected",
                "2 Connected",
                "1 Disconnected IoError",
                "2 Disconnected PeerClosed",
                "all down",
                "1 Connected",
                "recovered"
            ],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task BrokerWithSeveralConnections_ReportsOnlyTheFirstOpenAndTheLastClose(
        CancellationToken cancellationToken)
    {
        var listener = new RecordingClientStateListener();
        var notifier = new ClientStateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.PeerClosed);
        notifier.OnConnectionFailed(1, Host, 9092, new SocketException((int)SocketError.ConnectionRefused));
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.Timeout);
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(
            ["1 Connected", "1 Disconnected Timeout", "all down"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task RepeatedConnectionFailures_AreReportedOnce_UntilTheFailureChangesOrTheBrokerConnects()
    {
        var listener = new RecordingClientStateListener();
        var notifier = new ClientStateNotifier(listener);
        var refused = new SocketException((int)SocketError.ConnectionRefused);
        var rejected = new AuthenticationException(ErrorCode.SaslAuthenticationFailed, "bad credentials");

        notifier.OnConnectionFailed(-1, Host, 9092, refused);
        notifier.OnConnectionFailed(-1, Host, 9092, refused);
        notifier.OnConnectionFailed(-1, Host, 9092, rejected);
        notifier.OnConnectionFailed(-1, Host, 9092, rejected);
        notifier.OnConnectionOpened(4, Host, 9092);
        notifier.OnConnectionClosed(4, Host, 9092, DisconnectReason.PeerClosed);
        notifier.OnConnectionFailed(-1, Host, 9092, refused);
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(
            [
                "-1 ConnectionFailed",
                "all down",
                "-1 AuthenticationFailed",
                "4 Connected",
                "recovered",
                "4 Disconnected PeerClosed",
                "all down",
                "4 ConnectionFailed"
            ],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        BrokerStateChange[] changes = [.. listener.BrokerChanges];
        await Assert.That(changes[0].Error).IsSameReferenceAs(refused);
        await Assert.That(changes[1].Error).IsSameReferenceAs(rejected);
        await Assert.That(changes[1].Host).IsEqualTo(Host);
        await Assert.That(changes[1].Port).IsEqualTo(9092);
        await Assert.That(changes[2].Error).IsNull();
    }

    [Test]
    public async Task FailedAttempt_WhileAnotherConnectionToTheBrokerIsOpen_IsNotReported()
    {
        var listener = new RecordingClientStateListener();
        var notifier = new ClientStateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionFailed(1, Host, 9092, new SocketException((int)SocketError.ConnectionRefused));
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(["1 Connected"]);
    }

    [Test]
    public async Task IdleAndClientClosedConnections_DoNotCountAsBrokersDown()
    {
        var listener = new RecordingClientStateListener();
        var notifier = new ClientStateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionOpened(2, Host, 9093);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.Idle);
        notifier.OnConnectionClosed(2, Host, 9093, DisconnectReason.ClientClose);
        notifier.OnConnectionFailed(3, Host, 9094, new OperationCanceledException());
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(
            ["1 Connected", "2 Connected", "1 Disconnected Idle"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ConnectionTheClientReplacesItself_IsNotReportedAsANewConnection()
    {
        var listener = new RecordingClientStateListener();
        var notifier = new ClientStateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.ClientClose);
        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.Idle);
        notifier.OnConnectionOpened(1, Host, 9092);
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(
            ["1 Connected", "1 Disconnected Idle", "1 Connected"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task BrokerThatMovesToANewAddress_OldAddressFailureDoesNotReportAllBrokersDown()
    {
        var listener = new RecordingClientStateListener();
        var addresses = new BrokerAddresses();
        ClientStateNotifier notifier = addresses.CreateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionOpened(2, Host, 9093);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.PeerClosed);
        notifier.OnConnectionFailed(1, Host, 9092, new SocketException((int)SocketError.ConnectionRefused));
        addresses.Move(1, "moved", 9092);
        notifier.OnConnectionOpened(1, "moved", 9092);
        notifier.OnConnectionClosed(1, "moved", 9092, DisconnectReason.Idle);
        notifier.OnConnectionClosed(2, Host, 9093, DisconnectReason.Idle);
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(
            [
                "1 Connected",
                "2 Connected",
                "1 Disconnected PeerClosed",
                "1 ConnectionFailed",
                "1 Connected",
                "1 Disconnected Idle",
                "2 Disconnected Idle"
            ],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task BrokerThatMovesTwice_RetiresEveryOldAddress()
    {
        var listener = new RecordingClientStateListener();
        var addresses = new BrokerAddresses();
        ClientStateNotifier notifier = addresses.CreateNotifier(listener);

        notifier.OnConnectionOpened(2, Host, 9093);
        notifier.OnConnectionFailed(1, Host, 9092, new SocketException((int)SocketError.ConnectionRefused));
        addresses.Move(1, "first-move", 9092);
        notifier.OnConnectionFailed(1, "first-move", 9092, new SocketException((int)SocketError.ConnectionRefused));
        notifier.OnConnectionOpened(3, Host, 9094);
        addresses.Move(1, "second-move", 9092);
        notifier.OnConnectionOpened(1, "second-move", 9092);
        notifier.OnConnectionClosed(1, "second-move", 9092, DisconnectReason.Idle);
        notifier.OnConnectionClosed(2, Host, 9093, DisconnectReason.Idle);
        notifier.OnConnectionClosed(3, Host, 9094, DisconnectReason.Idle);
        await notifier.DisposeAsync();

        // Neither failed old address of broker 1 survives to make the idle cluster look down.
        await Assert.That(listener.Drain()).IsEquivalentTo(
            [
                "2 Connected",
                "1 ConnectionFailed",
                "1 ConnectionFailed",
                "3 Connected",
                "1 Connected",
                "1 Disconnected Idle",
                "2 Disconnected Idle",
                "3 Disconnected Idle"
            ],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task BrokerThatMovesWhileTheOldConnectionDrains_OldAddressLossDoesNotReportAllBrokersDown()
    {
        var listener = new RecordingClientStateListener();
        var addresses = new BrokerAddresses();
        ClientStateNotifier notifier = addresses.CreateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        addresses.Move(1, "moved", 9092);
        notifier.OnConnectionOpened(1, "moved", 9092);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.PeerClosed);
        notifier.OnConnectionClosed(1, "moved", 9092, DisconnectReason.Idle);
        await notifier.DisposeAsync();

        // The drained old address is forgotten once it closes, so the idle cluster does not look down.
        await Assert.That(listener.Drain()).IsEquivalentTo(
            [
                "1 Connected",
                "1 Connected",
                "1 Disconnected PeerClosed",
                "1 Disconnected Idle"
            ],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task LateFailureAtAnAddressTheBrokerMovedAwayFrom_IsNotReported()
    {
        var listener = new RecordingClientStateListener();
        var addresses = new BrokerAddresses();
        ClientStateNotifier notifier = addresses.CreateNotifier(listener);

        addresses.Move(1, "moved", 9092);
        notifier.OnConnectionOpened(1, "moved", 9092);
        notifier.OnConnectionFailed(1, Host, 9092, new SocketException((int)SocketError.ConnectionRefused));
        notifier.OnConnectionClosed(1, "moved", 9092, DisconnectReason.Idle);
        await notifier.DisposeAsync();

        // The attempt that started before the move fails after it, but the idle cluster does not look down.
        await Assert.That(listener.Drain()).IsEquivalentTo(
            ["1 Connected", "1 Disconnected Idle"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task LateSetupAtAnOldAddress_DoesNotHideTheLossOfTheCurrentAddress()
    {
        var listener = new RecordingClientStateListener();
        var addresses = new BrokerAddresses();
        ClientStateNotifier notifier = addresses.CreateNotifier(listener);

        addresses.Move(1, "moved", 9092);
        notifier.OnConnectionOpened(1, "moved", 9092);
        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionClosed(1, "moved", 9092, DisconnectReason.PeerClosed);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.ClientClose);
        await notifier.DisposeAsync();

        // The stale setup is neither reported nor allowed to hide that the broker's real address failed.
        await Assert.That(listener.Drain()).IsEquivalentTo(
            ["1 Connected", "1 Disconnected PeerClosed", "all down"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task BootstrapConnectionThatLearnsItsBrokerId_IsRetiredWhenTheBrokerMoves()
    {
        var listener = new RecordingClientStateListener();
        var addresses = new BrokerAddresses();
        ClientStateNotifier notifier = addresses.CreateNotifier(listener);

        // A bootstrap connection opens before metadata names its broker, then closes as broker 1.
        notifier.OnConnectionOpened(-1, Host, 9092);
        notifier.OnConnectionOpened(2, Host, 9093);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.PeerClosed);
        addresses.Move(1, "moved", 9092);
        notifier.OnConnectionOpened(1, "moved", 9092);
        notifier.OnConnectionClosed(1, "moved", 9092, DisconnectReason.Idle);
        notifier.OnConnectionClosed(2, Host, 9093, DisconnectReason.Idle);
        await notifier.DisposeAsync();

        // The old failed address belongs to broker 1, so it is retired and the idle cluster does not look down.
        await Assert.That(listener.Drain()).IsEquivalentTo(
            [
                "-1 Connected",
                "2 Connected",
                "1 Disconnected PeerClosed",
                "1 Connected",
                "1 Disconnected Idle",
                "2 Disconnected Idle"
            ],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task HostsThatDifferOnlyInCase_AreOneEndpoint()
    {
        var listener = new RecordingClientStateListener();
        var notifier = new ClientStateNotifier(listener);

        notifier.OnConnectionOpened(1, "Broker", 9092);
        notifier.OnConnectionOpened(1, "broker", 9092);
        notifier.OnConnectionClosed(1, "BROKER", 9092, DisconnectReason.PeerClosed);
        notifier.OnConnectionClosed(1, "broker", 9092, DisconnectReason.PeerClosed);
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(
            ["1 Connected", "1 Disconnected PeerClosed", "all down"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task FatalError_IsReportedOnce()
    {
        var listener = new RecordingClientStateListener();
        var notifier = new ClientStateNotifier(listener);
        var first = new KafkaException(ErrorCode.ClusterAuthorizationFailed, "denied");

        notifier.ReportFatal(first);
        notifier.ReportFatal(new KafkaException(ErrorCode.UnknownServerError, "later"));
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(["fatal"]);
        await Assert.That(listener.FatalErrors.Single()).IsSameReferenceAs(first);
    }

    [Test]
    public async Task ListenerThatThrows_IsLogged_AndLaterNotificationsAreStillDelivered()
    {
        var logger = new CapturingLogger();
        var listener = new RecordingClientStateListener
        {
            OnNotification = static notification =>
            {
                if (notification == "1 Connected")
                {
                    throw new InvalidOperationException("listener bug");
                }
            }
        };
        var notifier = new ClientStateNotifier(listener, logger);

        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.PeerClosed);
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(
            ["1 Disconnected PeerClosed", "all down"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(logger.Messages.Count(static m => m.Level == LogLevel.Error)).IsEqualTo(1);
    }

    [Test]
    [Timeout(30_000)]
    public async Task BlockedListener_DoesNotBlockTheThreadThatReportsTheChange(CancellationToken cancellationToken)
    {
        using var entered = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        var listener = new RecordingClientStateListener
        {
            OnNotification = notification =>
            {
                if (notification == "1 Connected")
                {
                    entered.Release();
                    release.Wait(cancellationToken);
                }
            }
        };
        var notifier = new ClientStateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        await entered.WaitAsync(cancellationToken);

        // The listener is blocked in its first callback; reporting more changes still returns.
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.PeerClosed);
        notifier.ReportFatal(new KafkaException(ErrorCode.UnknownServerError, "fatal"));
        await Assert.That(listener.Drain()).IsEmpty();

        release.Set();
        await Assert.That(await listener.TakeAsync(4, cancellationToken)).IsEquivalentTo(
            ["1 Connected", "1 Disconnected PeerClosed", "all down", "fatal"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await notifier.DisposeAsync();
    }

    [Test]
    public async Task AfterStop_NewChangesAreDropped()
    {
        var listener = new RecordingClientStateListener();
        var notifier = new ClientStateNotifier(listener);

        notifier.OnConnectionOpened(1, Host, 9092);
        notifier.Stop();
        notifier.OnConnectionClosed(1, Host, 9092, DisconnectReason.PeerClosed);
        notifier.ReportFatal(new KafkaException(ErrorCode.UnknownServerError, "fatal"));
        await notifier.DisposeAsync();

        await Assert.That(listener.Drain()).IsEquivalentTo(["1 Connected"]);
    }

    /// <summary>The broker addresses a connection pool has registered, as the notifier sees them.</summary>
    private sealed class BrokerAddresses
    {
        private readonly Dictionary<int, (string Host, int Port)> _addresses = [];

        public void Move(int brokerId, string host, int port)
        {
            _addresses[brokerId] = (host, port);
        }

        public ClientStateNotifier CreateNotifier(RecordingClientStateListener listener)
        {
            return new ClientStateNotifier(listener, isCurrentAddress: IsCurrent);
        }

        private bool IsCurrent(int brokerId, string host, int port)
        {
            return !_addresses.TryGetValue(brokerId, out (string Host, int Port) address)
                || (address.Host == host && address.Port == port);
        }
    }
}
