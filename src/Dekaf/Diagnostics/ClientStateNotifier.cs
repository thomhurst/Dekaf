using System.Threading.Channels;
using Dekaf.Errors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Diagnostics;

/// <summary>Receives the open and close of one physical broker connection.</summary>
internal interface IConnectionStateObserver
{
    void OnConnectionOpened(int brokerId, string host, int port);

    void OnConnectionClosed(int brokerId, string host, int port, DisconnectReason reason);
}

/// <summary>
/// Turns connection lifecycle events and fatal errors of one client into
/// <see cref="IClientStateListener"/> notifications.
/// </summary>
/// <remarks>
/// Every input is a connection open, close or failed attempt, or a fatal error: never per
/// message or per request. State is kept per broker endpoint under one lock, and notifications
/// are queued under that lock so they keep their order. A single background reader invokes the
/// listener; the channel never runs continuations synchronously, so a listener never runs on the
/// thread that reported the change.
/// </remarks>
internal sealed partial class ClientStateNotifier : IConnectionStateObserver, IAsyncDisposable
{
    private static readonly TimeSpan s_drainTimeout = TimeSpan.FromSeconds(5);

    private readonly IClientStateListener _listener;
    private readonly ILogger _logger;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Channel<object> _notifications = Channel.CreateUnbounded<object>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Lock _sync = new();
    private readonly Dictionary<(string Host, int Port), EndpointState> _endpoints = [];
    private readonly List<(string Host, int Port)> _retiredEndpoints = [];
    private readonly Task _dispatchTask;
    private long _openSequence;
    private bool _allBrokersDown;
    private int _fatalReported;
    private int _disposed;

    public ClientStateNotifier(
        IClientStateListener listener,
        ILogger? logger = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _listener = listener ?? throw new ArgumentNullException(nameof(listener));
        _logger = logger ?? NullLogger.Instance;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _dispatchTask = DispatchAsync();
    }

    public void OnConnectionOpened(int brokerId, string host, int port)
    {
        lock (_sync)
        {
            EndpointState state = GetEndpoint(brokerId, host, port);
            state.OpenConnections++;
            state.Status = EndpointStatus.Connected;
            state.LastOpened = ++_openSequence;
            RetireOtherAddresses(state);
            if (!state.ReportedConnected)
            {
                // A connection the client replaced itself was never reported as lost.
                state.ReportedConnected = true;
                Publish(CreateChange(state, host, port, BrokerStateChangeKind.Connected));
            }

            UpdateConnectivity();
        }
    }

    public void OnConnectionClosed(int brokerId, string host, int port, DisconnectReason reason)
    {
        lock (_sync)
        {
            EndpointState state = GetEndpoint(brokerId, host, port);
            if (state.OpenConnections > 0)
            {
                state.OpenConnections--;
            }

            if (state.OpenConnections > 0)
            {
                return;
            }

            if (reason == DisconnectReason.ClientClose)
            {
                // The client retired or closed the connection itself; the broker's state is unknown.
                state.Status = EndpointStatus.Unknown;
            }
            else
            {
                state.Status = reason == DisconnectReason.Idle ? EndpointStatus.Unknown : EndpointStatus.Failing;
                state.ReportedConnected = false;
                Publish(CreateChange(
                    state,
                    host,
                    port,
                    BrokerStateChangeKind.Disconnected,
                    disconnectReason: ToPublicReason(reason)));
            }

            if (HasMovedAway(state))
            {
                // The broker connected at a newer address while this one drained, so forget it.
                _endpoints.Remove((host, port));
            }

            UpdateConnectivity();
        }
    }

    public void OnConnectionFailed(int brokerId, string host, int port, Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            // The pool or the operation was cancelled; the broker did not fail.
            return;
        }

        BrokerStateChangeKind kind =
            BrokerMetrics.ClassifyConnectionFailure(exception) == BrokerMetrics.ErrorAuthentication
                ? BrokerStateChangeKind.AuthenticationFailed
                : BrokerStateChangeKind.ConnectionFailed;
        EndpointStatus status = kind == BrokerStateChangeKind.AuthenticationFailed
            ? EndpointStatus.AuthenticationFailed
            : EndpointStatus.ConnectionFailed;

        lock (_sync)
        {
            EndpointState state = GetEndpoint(brokerId, host, port);
            if (state.OpenConnections > 0 || state.Status == status)
            {
                // Another connection to the broker is open, or this failure was already reported.
                return;
            }

            state.Status = status;
            state.ReportedConnected = false;
            Publish(CreateChange(state, host, port, kind, error: exception));
            UpdateConnectivity();
        }
    }

    public void ReportFatal(KafkaException exception)
    {
        if (Interlocked.Exchange(ref _fatalReported, 1) == 0)
        {
            _notifications.Writer.TryWrite(exception);
        }
    }

    /// <summary>Stops accepting notifications; those already queued are still delivered.</summary>
    public void Stop()
    {
        _notifications.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        try
        {
            await _dispatchTask.WaitAsync(s_drainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A listener that blocks must not block disposal; the dispatcher ends after it returns.
            LogDrainTimedOut(s_drainTimeout.TotalSeconds);
        }
    }

    private EndpointState GetEndpoint(int brokerId, string host, int port)
    {
        if (!_endpoints.TryGetValue((host, port), out EndpointState? state))
        {
            state = new EndpointState();
            _endpoints.Add((host, port), state);
        }

        if (brokerId >= 0)
        {
            state.BrokerId = brokerId;
        }

        return state;
    }

    /// <summary>
    /// Forgets the idle or failed addresses the broker of <paramref name="current"/> used before
    /// it moved, so a failure at an address the client no longer uses cannot report all brokers down.
    /// </summary>
    private void RetireOtherAddresses(EndpointState current)
    {
        if (current.BrokerId < 0)
        {
            return;
        }

        // Removing while enumerating throws on .NET Framework (the netstandard2.0 asset), so collect the keys first.
        foreach (KeyValuePair<(string Host, int Port), EndpointState> endpoint in _endpoints)
        {
            EndpointState state = endpoint.Value;
            if (!ReferenceEquals(state, current) && state.BrokerId == current.BrokerId && state.OpenConnections == 0)
            {
                _retiredEndpoints.Add(endpoint.Key);
            }
        }

        foreach ((string Host, int Port) key in _retiredEndpoints)
        {
            _endpoints.Remove(key);
        }

        _retiredEndpoints.Clear();
    }

    /// <summary>
    /// Whether the broker of <paramref name="state"/> opened a connection at another address after
    /// its last connection at this one opened.
    /// </summary>
    private bool HasMovedAway(EndpointState state)
    {
        if (state.BrokerId < 0)
        {
            return false;
        }

        foreach (EndpointState other in _endpoints.Values)
        {
            if (!ReferenceEquals(other, state) && other.BrokerId == state.BrokerId && other.LastOpened > state.LastOpened)
            {
                return true;
            }
        }

        return false;
    }

    private BrokerStateChange CreateChange(
        EndpointState state,
        string host,
        int port,
        BrokerStateChangeKind kind,
        BrokerDisconnectReason? disconnectReason = null,
        Exception? error = null)
    {
        return new BrokerStateChange
        {
            BrokerId = state.BrokerId,
            Host = host,
            Port = port,
            Kind = kind,
            DisconnectReason = disconnectReason,
            Error = error,
            OccurredAtUtc = _utcNow()
        };
    }

    private void UpdateConnectivity()
    {
        bool anyConnected = false;
        bool anyFailing = false;
        foreach (EndpointState state in _endpoints.Values)
        {
            if (state.OpenConnections > 0)
            {
                anyConnected = true;
                break;
            }

            anyFailing |= state.Status is EndpointStatus.Failing
                or EndpointStatus.ConnectionFailed
                or EndpointStatus.AuthenticationFailed;
        }

        bool allBrokersDown = !anyConnected && anyFailing;
        if (allBrokersDown == _allBrokersDown)
        {
            return;
        }

        _allBrokersDown = allBrokersDown;
        Publish(new ClientConnectivityChange
        {
            AllBrokersDown = allBrokersDown,
            OccurredAtUtc = _utcNow()
        });
    }

    private void Publish(object notification)
    {
        _notifications.Writer.TryWrite(notification);
    }

    private async Task DispatchAsync()
    {
        ChannelReader<object> reader = _notifications.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out object? notification))
            {
                Invoke(notification);
            }
        }
    }

    private void Invoke(object notification)
    {
        try
        {
            switch (notification)
            {
                case BrokerStateChange change:
                    _listener.OnBrokerStateChanged(change);
                    break;
                case ClientConnectivityChange change:
                    _listener.OnConnectivityChanged(change);
                    break;
                case KafkaException exception:
                    _listener.OnFatalError(exception);
                    break;
            }
        }
        catch (Exception ex)
        {
            LogListenerFailed(ex, notification.GetType().Name);
        }
    }

    private static BrokerDisconnectReason ToPublicReason(DisconnectReason reason)
    {
        return reason switch
        {
            DisconnectReason.PeerClosed => BrokerDisconnectReason.PeerClosed,
            DisconnectReason.IoError => BrokerDisconnectReason.IoError,
            DisconnectReason.Timeout => BrokerDisconnectReason.Timeout,
            DisconnectReason.Authentication => BrokerDisconnectReason.Authentication,
            DisconnectReason.Idle => BrokerDisconnectReason.Idle,
            _ => BrokerDisconnectReason.Unknown
        };
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Client state listener threw while handling {Notification}")]
    private partial void LogListenerFailed(Exception exception, string notification);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Client state listener did not finish its queued notifications within {TimeoutSeconds}s of disposal")]
    private partial void LogDrainTimedOut(double timeoutSeconds);

    private enum EndpointStatus
    {
        Unknown,
        Connected,
        Failing,
        ConnectionFailed,
        AuthenticationFailed
    }

    private sealed class EndpointState
    {
        public int BrokerId = -1;
        public int OpenConnections;
        public long LastOpened;
        public EndpointStatus Status;
        public bool ReportedConnected;
    }
}
