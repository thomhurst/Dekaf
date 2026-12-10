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
    private readonly Func<int, string, int, bool>? _isCurrentAddress;
    private readonly Channel<object> _notifications = Channel.CreateUnbounded<object>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Lock _sync = new();
    // Hosts compare case-insensitively, as in the connection pool, so one broker is one endpoint.
    private readonly Dictionary<(string Host, int Port), EndpointState> _endpoints = new(EndpointComparer.Instance);
    private readonly List<(string Host, int Port)> _retiredEndpoints = [];
    private readonly Task _dispatchTask;
    private bool _allBrokersDown;
    private int _fatalReported;
    private int _disposed;

    /// <param name="listener">Receives the notifications.</param>
    /// <param name="logger">Logs listener failures.</param>
    /// <param name="utcNow">The clock that stamps notifications.</param>
    /// <param name="isCurrentAddress">
    /// Whether an address is the one the client currently uses for a broker (broker ID, host, port).
    /// An address a broker moved away from is superseded: its failures are not reported and do not
    /// count towards all brokers being down. <see langword="null"/> treats every address as current.
    /// </param>
    public ClientStateNotifier(
        IClientStateListener listener,
        ILogger? logger = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<int, string, int, bool>? isCurrentAddress = null)
    {
        _listener = listener ?? throw new ArgumentNullException(nameof(listener));
        _logger = logger ?? NullLogger.Instance;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _isCurrentAddress = isCurrentAddress;
        _dispatchTask = DispatchAsync();
    }

    public void OnConnectionOpened(int brokerId, string host, int port)
    {
        lock (_sync)
        {
            EndpointState state = GetEndpoint(brokerId, host, port);
            state.OpenConnections++;
            state.Status = EndpointStatus.Connected;
            if (!state.ReportedConnected && !IsSuperseded(state.BrokerId, host, port))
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
            if (!_endpoints.TryGetValue((host, port), out EndpointState? state))
            {
                // Only a connection that was reported open is reported closed, so there is nothing to undo.
                return;
            }

            if (brokerId >= 0)
            {
                // A connection opened during bootstrap learns its broker ID later. Without it, the
                // endpoint could never be retired once the broker moves to another address.
                state.BrokerId = brokerId;
            }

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
                if (state.ReportedConnected)
                {
                    // A superseded address that was never reported connected is not reported lost either.
                    state.ReportedConnected = false;
                    Publish(CreateChange(
                        state,
                        host,
                        port,
                        BrokerStateChangeKind.Disconnected,
                        disconnectReason: ToPublicReason(reason)));
                }
            }

            // UpdateConnectivity forgets the address if the broker has moved away from it.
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
            if (IsSuperseded(brokerId, host, port))
            {
                // A late attempt at an address the broker has moved away from says nothing about the broker.
                return;
            }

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

    private bool IsSuperseded(int brokerId, string host, int port)
    {
        return brokerId >= 0 && _isCurrentAddress is { } isCurrentAddress && !isCurrentAddress(brokerId, host, port);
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
        foreach (KeyValuePair<(string Host, int Port), EndpointState> endpoint in _endpoints)
        {
            EndpointState state = endpoint.Value;
            if (state.OpenConnections > 0)
            {
                // An open connection counts even at a superseded address: it is still usable until it closes.
                anyConnected = true;
                continue;
            }

            if (IsSuperseded(state.BrokerId, endpoint.Key.Host, endpoint.Key.Port))
            {
                // The broker moved away from this address, so its last failure no longer describes the broker.
                _retiredEndpoints.Add(endpoint.Key);
                continue;
            }

            anyFailing |= state.Status is EndpointStatus.Failing
                or EndpointStatus.ConnectionFailed
                or EndpointStatus.AuthenticationFailed;
        }

        // Removing while enumerating throws on .NET Framework (the netstandard2.0 asset), so remove afterwards.
        foreach ((string Host, int Port) key in _retiredEndpoints)
        {
            _endpoints.Remove(key);
        }

        _retiredEndpoints.Clear();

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
        public EndpointStatus Status;
        public bool ReportedConnected;
    }

    private sealed class EndpointComparer : IEqualityComparer<(string Host, int Port)>
    {
        public static readonly EndpointComparer Instance = new();

        public bool Equals((string Host, int Port) x, (string Host, int Port) y)
        {
            return x.Port == y.Port && StringComparer.OrdinalIgnoreCase.Equals(x.Host, y.Host);
        }

        public int GetHashCode((string Host, int Port) obj)
        {
            return (StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Host) * 31) + obj.Port;
        }
    }
}
