using Dekaf.Errors;

namespace Dekaf.Diagnostics;

/// <summary>
/// Receives push notifications when a client's broker connectivity changes or the client hits a
/// fatal error. Register it with <c>WithClientStateListener</c> on the producer, consumer, share
/// consumer or admin client builder.
/// </summary>
/// <remarks>
/// <para>
/// Callbacks run one at a time, in the order the changes happened, on a background task that is
/// separate from the client's network and fetch loops; they never run inline on a socket read or
/// a produce or consume call. A slow callback delays later notifications, never the client.
/// Exceptions a callback throws are logged and ignored.
/// </para>
/// <para>
/// Notifications report changes, not every attempt: a broker that keeps refusing connections
/// reports <see cref="BrokerStateChangeKind.ConnectionFailed"/> once, until it connects again or
/// fails in a different way. Connections the client closes itself (on disposal, or when it retires
/// a connection) are not reported. Each notification is allocated when the state changes, never
/// per message. <see cref="IKafkaClientStatusProvider.GetStatus"/> returns the current state for
/// polling.
/// </para>
/// </remarks>
public interface IClientStateListener
{
    /// <summary>
    /// Called when a broker becomes reachable, loses its last connection, or starts failing to
    /// connect.
    /// </summary>
    void OnBrokerStateChanged(BrokerStateChange change);

    /// <summary>
    /// Called when the client loses every broker connection (with the latest connection attempts
    /// failing), and again when it connects to a broker afterwards.
    /// </summary>
    void OnConnectivityChanged(ClientConnectivityChange change);

    /// <summary>
    /// Called once, with the first error that leaves the client unusable
    /// (<see cref="KafkaException.IsFatal"/>). Dispose the client and create a new one.
    /// </summary>
    /// <remarks>
    /// Consumers report the error that stopped their background fetch, and transactional producers
    /// report the error that made the producer fatal. Producers that are not transactional, share
    /// consumers and admin clients recover from every error by themselves and never call this.
    /// </remarks>
    void OnFatalError(KafkaException exception);
}

/// <summary>The kind of broker connectivity change reported by <see cref="BrokerStateChange"/>.</summary>
public enum BrokerStateChangeKind
{
    /// <summary>The client opened its first connection to the broker.</summary>
    Connected,

    /// <summary>
    /// The broker's last open connection ended; <see cref="BrokerStateChange.DisconnectReason"/>
    /// says why.
    /// </summary>
    Disconnected,

    /// <summary>
    /// A connection attempt failed while the client had no open connection to the broker
    /// (refused, timed out, DNS or TLS failure, for example).
    /// </summary>
    ConnectionFailed,

    /// <summary>
    /// A connection attempt failed authentication (SASL, or a rejected TLS handshake) while the
    /// client had no open connection to the broker.
    /// </summary>
    AuthenticationFailed
}

/// <summary>Why a broker's last open connection ended.</summary>
public enum BrokerDisconnectReason
{
    /// <summary>The reason was not recorded.</summary>
    Unknown,

    /// <summary>The broker closed the connection.</summary>
    PeerClosed,

    /// <summary>A socket read or write failed.</summary>
    IoError,

    /// <summary>A request got no response within the request timeout.</summary>
    Timeout,

    /// <summary>Reauthentication failed on the open connection.</summary>
    Authentication,

    /// <summary>
    /// The client closed the connection after it was idle for <c>connections.max.idle.ms</c>.
    /// The broker is not known to be unavailable, so this does not count towards
    /// <see cref="ClientConnectivityChange.AllBrokersDown"/>.
    /// </summary>
    Idle
}

/// <summary>A change in the client's connectivity to one broker.</summary>
public sealed class BrokerStateChange
{
    /// <summary>
    /// Broker node ID, or <c>-1</c> for a bootstrap endpoint whose node ID is not known yet.
    /// </summary>
    public required int BrokerId
    {
        get; init;
    }

    /// <summary>Broker host.</summary>
    public required string Host
    {
        get; init;
    }

    /// <summary>Broker port.</summary>
    public required int Port
    {
        get; init;
    }

    /// <summary>What changed.</summary>
    public required BrokerStateChangeKind Kind
    {
        get; init;
    }

    /// <summary>
    /// Why the connection ended, for <see cref="BrokerStateChangeKind.Disconnected"/>; otherwise
    /// <see langword="null"/>.
    /// </summary>
    public BrokerDisconnectReason? DisconnectReason
    {
        get; init;
    }

    /// <summary>
    /// The failure, for <see cref="BrokerStateChangeKind.ConnectionFailed"/> and
    /// <see cref="BrokerStateChangeKind.AuthenticationFailed"/>; otherwise <see langword="null"/>.
    /// </summary>
    public Exception? Error
    {
        get; init;
    }

    /// <summary>UTC time at which the client observed the change.</summary>
    public required DateTimeOffset OccurredAtUtc
    {
        get; init;
    }
}

/// <summary>A change in whether the client can reach any broker.</summary>
public sealed class ClientConnectivityChange
{
    /// <summary>
    /// <see langword="true"/> when the client has no open broker connection and its latest
    /// connection attempts or connections failed; <see langword="false"/> when it has connected
    /// to a broker again.
    /// </summary>
    public required bool AllBrokersDown
    {
        get; init;
    }

    /// <summary>UTC time at which the client observed the change.</summary>
    public required DateTimeOffset OccurredAtUtc
    {
        get; init;
    }
}
