using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks.Sources;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.Telemetry;
using Microsoft.Extensions.Logging;

namespace Dekaf.Networking;

/// <summary>
/// Helper methods for connection configuration.
/// </summary>
internal static class ConnectionHelper
{
    /// <summary>
    /// Reads a variable-length unsigned integer from a span using Kafka's varint encoding.
    /// Shared by KafkaConnection and PooledPendingRequest for tagged field parsing.
    /// </summary>
    public static (int value, int bytesRead, bool success) ReadUnsignedVarInt(ReadOnlySpan<byte> span)
    {
        int result = 0;
        int shift = 0;
        int bytesRead = 0;

        while (bytesRead < span.Length && shift < 35)
        {
            byte b = span[bytesRead++];
            result |= (b & 0x7F) << shift;

            if ((b & 0x80) == 0)
            {
                // The fifth byte carries bits 28-31; setting bit 31 or any higher bit exceeds Int32 and
                // would be truncated or turn the value negative.
                if (shift == 28 && b > 0x07)
                {
                    return (result, bytesRead, false);
                }

                return (result, bytesRead, true);
            }

            shift += 7;
        }

        // Incomplete data (ran out of bytes) or malformed (exceeded 5-byte VarInt limit)
        return (result, bytesRead, false);
    }

    // Correlation ID is always first in the response header.
    internal const int MinimumResponseFrameSize = 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ValidateResponseFrameSize(int frameSize, int maxFrameSize)
    {
        if (frameSize < MinimumResponseFrameSize || frameSize > maxFrameSize)
        {
            ThrowInvalidResponseFrameSize(frameSize, maxFrameSize);
        }
    }

    // The stream is out of step (a non-Kafka peer, corruption, or a frame above the local cap),
    // so the connection is closed. That is a transport failure, as in Java, where an invalid
    // receive disconnects the channel: the request may succeed on a new connection, and a
    // code-less exception was not retriable anywhere.
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidResponseFrameSize(int frameSize, int maxFrameSize)
    {
        throw new KafkaException(
            ErrorCode.NetworkException,
            $"Invalid response frame size {frameSize}. Expected between {MinimumResponseFrameSize} and {maxFrameSize} bytes.",
            isRetriable: true);
    }
}

/// <summary>
/// A multiplexed connection to a Kafka broker. Requests are written directly to the
/// socket/stream; responses are framed by <see cref="ResponseFrameReader"/> straight
/// into pooled arrays (one user-space copy) and dispatched by correlation id.
/// </summary>
public sealed partial class KafkaConnection :
    IKafkaConnection,
    IKafkaCapabilityProvider,
    IIdleTrackedKafkaConnection,
    IKafkaConnectionStatusSource,
    IRetirableKafkaConnection,
    IKafkaPipelinedWriteCompletionConnection,
    IKafkaRequestWriteObserverConnection,
    IKafkaRequestCancellationConnection,
    IKafkaRequestAfterWriteCancellationConnection
{
    private readonly string _host;
    private readonly int _port;
    private readonly string? _clientId;
    private readonly ILogger _logger;
    private readonly ConnectionOptions _options;
    private readonly ResponseBufferPool _responseBufferPool;
    private readonly bool _responseMemoryAdmissionsEnabled;
    private readonly Func<int, ResponseFrameAdmission> _responseFrameAdmission;
    private readonly Func<Task, TimeSpan, Task> _waitForAbandonedWriteAsync;
    private readonly BrokerThrottleState _brokerThrottleState;
    private readonly MetadataClusterIdentity? _metadataClusterIdentity;

    private Socket? _socket;
    private string? _resolvedTargetHost;
    private Stream? _stream;
    // True once ConnectCoreAsync wrapped _stream in an SslStream. Captured at connect time
    // so the reader construction and teardown ordering don't re-derive it from stream types.
    private bool _isTls;
    private ResponseFrameReader? _frameReader;
    private PipeMemoryPool? _pipeMemoryPool;
    private readonly long _receiveTimeoutStopwatchTicks;

    // When non-null, this connection uses a shared pool owned by the ConnectionPool.
    // The connection must NOT dispose the shared pool — only its owner does.
    // When null, the connection creates and owns its own per-connection pool.
    private readonly PipeMemoryPool? _sharedPipeMemoryPool;

    // Each connection draws correlation IDs from its own sequence, seeded from a process-wide
    // epoch once per connection. When connections are rapidly closed and reopened, the OS may
    // reuse local TCP ports; seeding each connection 2^20 IDs apart keeps a late packet from an
    // old connection from matching a request on its replacement, without a process-wide atomic
    // per request.
    private const int CorrelationIdEpochStride = 1 << 20;

    // Cap on cancelled correlation IDs to prevent unbounded growth when brokers
    // silently drop responses for timed-out requests. The tracker evicts oldest IDs
    // so recent cancellations continue suppressing late responses after the cap is hit.
    private const int MaxCancelledCorrelationIds = 10_000;
    // SASL handshake/auth responses are small; this pre-auth path must not honor untrusted large frame claims.
    private const int MaxSaslResponseFrameSize = 1024 * 1024;
    private const int MessageSizePrefixLength = 4;

    // RentedBufferWriter rents capacity + MessageSizePrefixLength. Subtracting the prefix keeps
    // small requests in the 4 KiB bucket instead of rounding every one up to 8 KiB.
    internal const int DefaultPreSerializeInitialCapacity = 4096 - MessageSizePrefixLength;

    // Segmented Produce metadata holds the request header, topic and partition framing, the
    // record batch headers and any copied short payloads. Without short payloads it fits the
    // 1 KiB bucket; the framer starts larger when its first pass counts more bytes.
    internal const int SegmentedProduceMetadataInitialCapacity = 1024 - MessageSizePrefixLength;
    private const int RequestHeaderSizeSlack = 128;
    private static int s_correlationIdEpoch;
    // Pending requests indexed by correlationId & _pendingRequestSlotMask. The table has at
    // least twice as many slots as _maxPendingRequests, so a sender always finds a free slot
    // within a few correlation IDs; an ID whose slot is still taken by an older request is
    // skipped (see AddPendingRequest).
    private readonly PooledPendingRequest?[] _pendingRequestTable;
    private readonly int _pendingRequestSlotMask;
    private readonly int _maxPendingRequests;
    // Wakes reservations that found every slot taken. Released only while fewer wake-ups are
    // queued than waiters are registered, so the uncontended path never touches it. Never
    // disposed: a request that completes after disposal still releases its slot.
    private readonly SemaphoreSlim _pendingRequestSlotWaiters = new(0);
    private readonly CancellationTokenSource _pendingRequestSlotCts = new();
    private TaskCompletionSource? _pendingRequestsDrained;
    private int _pendingRequestSlotWaiterCount;
    private int _nextCorrelationId;
    // Reserved and registered requests. A reservation increments it before the request is
    // registered, so it bounds the occupied slots of _pendingRequestTable.
    private int _pendingRequestCount;
    private int _leaseCount;
    private int _activeOperationCount;
    private int _retirementState;
    private readonly CancelledCorrelationIdTracker _cancelledCorrelationIds = new(MaxCancelledCorrelationIds);
    private readonly PendingRequestPool _pendingRequestPool;
    private readonly ClientTelemetryMetricCollector? _telemetryMetricCollector;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SaslReauthenticationGate? _reauthenticationGate;
    private const int ScatterGatherSenderIdle = 0;
    private const int ScatterGatherSenderActive = 1;
    private const int ScatterGatherSenderDisposed = 2;
    private int _scatterGatherSenderState;
    private SocketScatterGatherSender? _scatterGatherSender;

    private Task? _receiveTask;
    private CancellationTokenSource? _receiveCts;
    private readonly object _receiveTimeoutGate = new();
    private Timer? _receiveTimeoutTimer;
    private long _receiveTimeoutDeadlineTimestamp;
    private int _receiveTimeoutExpired;
    // 1 while the receive loop waits for response-memory admission. The broker has answered,
    // so OnReceiveTimeout treats the wait as progress instead of silence (issue #3816).
    private int _responseAdmissionWaiting;
    // Published, then the request re-checked, before a selected pool can reserve. A
    // cancellation that removes the request either is seen by that check or sees this flag,
    // so the reauthentication drain cannot miss an admission in progress.
    private int _responseAdmissionInProgress;
    private TaskCompletionSource? _reauthenticationResponsesDrained;
    // Receive-loop only: the request whose frame GetResponseFrameAdmission last bounded.
    private PendingRequestEntry _admissionRequest;
    // Receive-loop only: the request GetResponseFrameAdmission found for the frame being read,
    // so DispatchResponse does not look it up again.
    private PendingRequestEntry _admittedResponseRequest;
    private int _admittedResponseCorrelationId;
    // 1 while a receive-timeout callback is scheduled or executing. Invariant: a pending
    // request implies armed — established by StampReceiveTimeoutDeadline's CAS and the
    // dormant handoff in OnReceiveTimeout. Not reset on teardown; _disposed guards every
    // arm/fire path, and any future connection-reuse work must re-initialize this under
    // _receiveTimeoutGate after sends are fenced.
    private int _receiveTimeoutArmed;
    private OAuthBearerTokenProvider? _ownedTokenProvider;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private int _disposed;
    private int _connected;
    // The first DisconnectReason wins: teardown re-enters MarkDisposed from several paths.
    private int _disconnectReason;
    private int _disconnectRecorded;
    private IConnectionStateObserver? _stateObserver;
    // 0: not reported, 1: open reported, 2: closed. Pairs every reported open with one close.
    // Written, and the observer called, under _stateReportGate so a close never reaches the
    // observer before the open it pairs with.
    private int _stateReport;
    private readonly Lock _stateReportGate = new();
    private int _idleClose;
    // Maps a bootstrap connection's endpoint to the broker that metadata later registered there.
    private readonly Func<string, int, int>? _brokerIdResolver;
    private KafkaConnectionCapabilities? _capabilities;
    private readonly Action<KafkaConnectionCapabilities>? _capabilitiesObserver;
    private bool _hasReceivedResponse;
    private long _lastUsedTimestampMs = Dekaf.MonotonicClock.GetMilliseconds();
    private long _lastSuccessfulRequestTimestampMs;
    private long _lastConnectionStateChangeTimestampMs = Dekaf.MonotonicClock.GetMilliseconds();
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    // SASL re-authentication (KIP-368)
    private SaslSessionState? _saslSessionState;
    private Timer? _reauthTimer;
    // Consecutive pre-exchange re-authentication failures; only touched under _reauthLock.
    private int _reauthFailures;
    private readonly SemaphoreSlim _reauthLock = new(1, 1);
    private volatile bool _reauthenticating;

    // Certificates loaded from files that we own and must dispose
    private X509Certificate2Collection? _loadedCaCertificates;
    private X509Certificate2Collection? _loadedClientCertificates;
    private string? _tlsCertificateValidationFailure;

    public int BrokerId
    {
        get; private set;
    } = -1;
    public string Host => _host;
    public int Port => _port;
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _connected) != 0 && (_socket?.Connected ?? false);

    KafkaConnectionCapabilities IKafkaCapabilityProvider.Capabilities =>
        Volatile.Read(ref _capabilities)
        ?? throw new InvalidOperationException("Kafka connection is not ready: ApiVersions negotiation has not completed.");

    long IIdleTrackedKafkaConnection.LastUsedTimestampMs => Volatile.Read(ref _lastUsedTimestampMs);

    int IIdleTrackedKafkaConnection.PendingRequestCount => GetPendingRequestCount();

    void IIdleTrackedKafkaConnection.Touch()
    {
        Touch();
    }

    long IKafkaConnectionStatusSource.LastSuccessfulRequestTimestampMs =>
        Volatile.Read(ref _lastSuccessfulRequestTimestampMs);

    long IKafkaConnectionStatusSource.LastConnectionStateChangeTimestampMs =>
        Volatile.Read(ref _lastConnectionStateChangeTimestampMs);

    int IRetirableKafkaConnection.LeaseCount => Volatile.Read(ref _leaseCount);

    int IRetirableKafkaConnection.ActiveOperationCount => Volatile.Read(ref _activeOperationCount);

    bool IRetirableKafkaConnection.TryAcquireLease()
    {
        return TryAcquireLease();
    }

    void IRetirableKafkaConnection.ReleaseLease()
    {
        ReleaseLease();
    }

    void IRetirableKafkaConnection.BeginRetirement()
    {
        Interlocked.CompareExchange(ref _retirementState, 1, 0);
    }

    void IRetirableKafkaConnection.CompleteRetirement()
    {
        Volatile.Write(ref _retirementState, 2);
    }

    /// <summary>
    /// Gets the current SASL session state, if SASL authentication was performed.
    /// Returns null if no SASL authentication occurred or if re-authentication is disabled.
    /// </summary>
    internal SaslSessionState? SaslSession => _saslSessionState;

    internal bool IsResponseAdmissionWaiting => Volatile.Read(ref _responseAdmissionWaiting) != 0;

    private readonly struct PendingRequestEntry(PooledPendingRequest request, short version)
    {
        public PooledPendingRequest Request
        {
            get;
        } = request;
        public short Version
        {
            get;
        } = version;
    }

    /// <remarks>
    /// <paramref name="bufferMemory"/>, <paramref name="connectionsPerBroker"/> and
    /// <paramref name="brokerCount"/> previously sized the input pipe's backpressure
    /// thresholds; the direct-read receive path no longer buffers beyond one receive
    /// buffer per connection. The parameters remain for API compatibility.
    /// </remarks>
    public KafkaConnection(
        string host,
        int port,
        string? clientId = null,
        ConnectionOptions? options = null,
        ILogger<KafkaConnection>? logger = null,
        ulong bufferMemory = 33554432,
        int connectionsPerBroker = 1,
        int brokerCount = 1)
        : this(host, port, clientId, options, logger, ResponseBufferPool.Default)
    {
    }

    internal KafkaConnection(
        string host,
        int port,
        string? clientId,
        ConnectionOptions? options,
        ILogger<KafkaConnection>? logger,
        ResponseBufferPool responseBufferPool,
        ClientTelemetryMetricCollector? telemetryMetricCollector = null,
        Func<Task, TimeSpan, Task>? waitForAbandonedWriteAsync = null,
        bool responseMemoryAdmissionsEnabled = false,
        BrokerThrottleState? brokerThrottleState = null,
        Action<KafkaConnectionCapabilities>? capabilitiesObserver = null,
        MetadataClusterIdentity? metadataClusterIdentity = null,
        Func<string, int, int>? brokerIdResolver = null)
    {
        _host = host;
        _port = port;
        _clientId = clientId;
        _options = options ?? new ConnectionOptions();
        _reauthenticationGate = _options.SaslMechanism == SaslMechanism.None ? null : new SaslReauthenticationGate();
        PoolSizing.ConnectionPoolSizes connectionSizes = PoolSizing.ForConnection(_options.MaxInFlightRequestsPerConnection);
        _maxPendingRequests = connectionSizes.PendingRequests;
        _pendingRequestTable = new PooledPendingRequest?[GetPendingRequestTableSize(_maxPendingRequests)];
        _pendingRequestSlotMask = _pendingRequestTable.Length - 1;
        _nextCorrelationId = unchecked(Interlocked.Add(ref s_correlationIdEpoch, CorrelationIdEpochStride) - CorrelationIdEpochStride);
        _pendingRequestPool = new PendingRequestPool(connectionSizes.PendingRequests);
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<KafkaConnection>.Instance;
        _responseBufferPool = responseBufferPool;
        _responseMemoryAdmissionsEnabled = responseMemoryAdmissionsEnabled;
        _responseFrameAdmission = GetResponseFrameAdmission;
        _telemetryMetricCollector = telemetryMetricCollector;
        _brokerThrottleState = brokerThrottleState ?? new BrokerThrottleState(telemetryMetricCollector);
        _waitForAbandonedWriteAsync = waitForAbandonedWriteAsync ?? WaitForAbandonedWriteAsync;
        _capabilitiesObserver = capabilitiesObserver;
        _metadataClusterIdentity = metadataClusterIdentity;
        _brokerIdResolver = brokerIdResolver;
        _receiveTimeoutStopwatchTicks =
            (long)(_options.RequestTimeout.Ticks * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond);
    }

    /// <inheritdoc cref="KafkaConnection(string, int, string?, ConnectionOptions?, ILogger{KafkaConnection}?, ulong, int, int)"/>
    public KafkaConnection(
        int brokerId,
        string host,
        int port,
        string? clientId = null,
        ConnectionOptions? options = null,
        ILogger<KafkaConnection>? logger = null,
        ulong bufferMemory = 33554432,
        int connectionsPerBroker = 1,
        int brokerCount = 1)
        : this(host, port, clientId, options, logger, ResponseBufferPool.Default)
    {
        BrokerId = brokerId;
    }

    /// <summary>
    /// Internal constructor used by <see cref="ConnectionPool"/>. When <paramref name="sharedPipeMemoryPool"/>
    /// is provided, all connections sharing the same pool contribute to a single bounded set of
    /// cached arrays instead of each connection independently retaining up to <c>maxArraysPerBucket</c>
    /// arrays. This prevents WorkingSet growth proportional to connection count in multi-broker
    /// scenarios with adaptive scaling.
    /// </summary>
    internal KafkaConnection(
        int brokerId,
        string host,
        int port,
        string? clientId,
        ConnectionOptions? options,
        ILogger<KafkaConnection>? logger,
        ResponseBufferPool responseBufferPool,
        PipeMemoryPool? sharedPipeMemoryPool = null,
        ClientTelemetryMetricCollector? telemetryMetricCollector = null,
        bool responseMemoryAdmissionsEnabled = false,
        BrokerThrottleState? brokerThrottleState = null,
        Action<KafkaConnectionCapabilities>? capabilitiesObserver = null,
        MetadataClusterIdentity? metadataClusterIdentity = null,
        Func<string, int, int>? brokerIdResolver = null)
        : this(
            host,
            port,
            clientId,
            options,
            logger,
            responseBufferPool,
            telemetryMetricCollector,
            responseMemoryAdmissionsEnabled: responseMemoryAdmissionsEnabled,
            brokerThrottleState: brokerThrottleState,
            capabilitiesObserver: capabilitiesObserver,
            metadataClusterIdentity: metadataClusterIdentity,
            brokerIdResolver: brokerIdResolver)
    {
        BrokerId = brokerId;
        _sharedPipeMemoryPool = sharedPipeMemoryPool;
    }

    private static int GetPendingRequestTableSize(int maxPendingRequests)
    {
        // A power of two at least twice the pending-request limit: at most half the slots are
        // taken, so a new request skips few correlation IDs even behind a long-poll fetch.
        int size = 2;
        while (size < maxPendingRequests * 2)
        {
            size <<= 1;
        }

        return size;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref PooledPendingRequest? GetPendingRequestSlot(int correlationId)
    {
        return ref _pendingRequestTable[correlationId & _pendingRequestSlotMask];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int NextCorrelationId()
    {
        return Interlocked.Increment(ref _nextCorrelationId);
    }

    public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        return ConnectAsync(_options.ConnectionTimeout, cancellationToken);
    }

    internal async ValueTask ConnectAsync(TimeSpan connectionTimeout, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConnection));
        }

        if (IsConnected)
        {
            return;
        }

        await SemaphoreHelper.AcquireOrThrowDisposedAsync(_connectLock, nameof(KafkaConnection), cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KafkaConnection));
            }

            // Another caller completed connection while we waited
            if (IsConnected)
            {
                return;
            }

            await ConnectCoreAsync(connectionTimeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_connectLock);
        }
    }

    private async ValueTask ConnectCoreAsync(TimeSpan connectionTimeout, CancellationToken cancellationToken)
    {
        LogConnecting(_host, _port);

        Volatile.Write(ref _capabilities, null);

        using var connectTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeoutCts.CancelAfter(connectionTimeout);
        try
        {
            await ConnectWithinDeadlineAsync(connectTimeoutCts.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (connectTimeoutCts.IsCancellationRequested
                                                    && !cancellationToken.IsCancellationRequested)
        {
            // The setup deadline expired. Report it as a timeout so callers can tell it apart from
            // a cancellation that something else raised, such as a SASL credential provider.
            throw new TimeoutException(
                $"Connection setup to {_host}:{_port} did not complete within {connectionTimeout.TotalMilliseconds:0} ms.",
                ex);
        }
    }

    private async ValueTask ConnectWithinDeadlineAsync(CancellationToken setupCancellationToken, CancellationToken cancellationToken)
    {
        (Socket socket, string targetHost) socketResult;
        try
        {
            socketResult = await ConnectSocketAsync(setupCancellationToken).ConfigureAwait(false);
        }
        catch (DnsResolutionException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("DNS resolution was cancelled.", ex, cancellationToken);
        }

        (Socket socket, string targetHost) = socketResult;
        _socket = socket;
        _resolvedTargetHost = targetHost;

        Stream networkStream = new NetworkStream(_socket, ownsSocket: false);

        if (_options.UseTls || _options.TlsConfig is not null)
        {
            _tlsCertificateValidationFailure = null;
#if NETSTANDARD2_0
            var sslStream = new SslStream(
                networkStream,
                leaveInnerStreamOpen: false,
                BuildRemoteCertificateValidationCallback());
#else
            var sslStream = new SslStream(networkStream, leaveInnerStreamOpen: false);
#endif
            try
            {
#if NETSTANDARD2_0
                await AuthenticateAsClientNetStandardAsync(sslStream, targetHost, setupCancellationToken)
                    .ConfigureAwait(false);
#else
                SslClientAuthenticationOptions sslOptions = BuildSslClientAuthenticationOptions(targetHost);
                await sslStream.AuthenticateAsClientAsync(sslOptions, setupCancellationToken).ConfigureAwait(false);
#endif
            }
            catch (Exception ex)
            {
                await DisposeFailedTlsStreamAsync(sslStream).ConfigureAwait(false);

                if (ex is not System.Security.Authentication.AuthenticationException authenticationException)
                {
                    throw;
                }

                // TLS handshake failures surface here — primarily a rejected certificate, but .NET
                // also throws this type for negotiation/protocol mismatches. We deliberately treat
                // them all as fatal: TLS configuration is cluster-wide, so the same failure would
                // recur on every broker, and trying the rest only delays surfacing the real cause.
                // Wrap as a Dekaf AuthenticationException (a KafkaException) so callers can catch it
                // and metadata refresh treats it as fatal instead of masking it behind a generic
                // "failed to refresh metadata" error.
                string? validationFailure = _tlsCertificateValidationFailure;
                string message = string.IsNullOrWhiteSpace(validationFailure)
                    ? $"TLS handshake failed: {authenticationException.Message}"
                    : $"TLS handshake failed: {authenticationException.Message} Certificate validation: {validationFailure}";
                throw AuthenticationException.FromTlsHandshake(message, authenticationException);
            }

            networkStream = sslStream;
            _isTls = true;
        }

        _stream = networkStream;

        // Perform SASL authentication if configured
        if (_options.SaslMechanism != SaslMechanism.None)
        {
            await PerformSaslAuthenticationAsync(setupCancellationToken).ConfigureAwait(false);
        }

        // Release the previous reader's buffer (reconnect path) before its source pool
        // is potentially replaced below.
        _frameReader?.Dispose();

        // Use a shared pool if provided by the ConnectionPool, otherwise create a per-connection
        // pool. The shared pool bounds total retained memory across all connections to a single
        // set of cached arrays, preventing WorkingSet growth proportional to connection count
        // in multi-broker scenarios. Per-connection pools are used as a fallback for connections
        // created outside of a ConnectionPool (e.g., in tests).
        if (_sharedPipeMemoryPool is not null)
        {
            // Shared pool — don't dispose the previous reference (it's the same shared instance).
            // On reconnect, _pipeMemoryPool already equals _sharedPipeMemoryPool; this is a
            // harmless no-op reassignment that keeps the code path uniform.
            _pipeMemoryPool = _sharedPipeMemoryPool;
        }
        else
        {
            // Per-connection pool prevents WorkingSet growth from ArrayPool<byte>.Shared's
            // TLS caches that grow per-thread but never shrink. See PipeMemoryPool for details.
            _pipeMemoryPool?.Dispose();
            _pipeMemoryPool = new PipeMemoryPool();
        }

        int readBufferSize = _options.ReceiveBufferSize > 0 ? _options.ReceiveBufferSize : 65536;

        // Plain TCP reads bypass the Stream abstraction and receive directly from the
        // Socket; TLS reads must go through the SslStream for decryption. Either way the
        // frame body is received straight into the pooled response array — there is no
        // intermediate pipe, so response payloads are copied exactly once (issue #1757).
        _frameReader = new ResponseFrameReader(
            _socket,
            _isTls ? _stream : null,
            readBufferSize,
            _responseBufferPool,
            _pipeMemoryPool,
            OnReceiveLoopBytesRead,
            _responseMemoryAdmissionsEnabled ? OnResponseAdmissionWait : null);

        _receiveCts = new CancellationTokenSource();
        _receiveTask = ReceiveLoopAsync(_receiveCts.Token);

        KafkaConnectionCapabilities capabilities = await NegotiateCapabilitiesAsync(setupCancellationToken).ConfigureAwait(false);
        _capabilitiesObserver?.Invoke(capabilities);
        Volatile.Write(ref _capabilities, capabilities);

        long connectedTimestampMs = Dekaf.MonotonicClock.GetMilliseconds();
        Touch(connectedTimestampMs);
        Volatile.Write(ref _lastConnectionStateChangeTimestampMs, connectedTimestampMs);
        Interlocked.Exchange(ref _connected, 1);
        ReportOpened();
        if (Volatile.Read(ref _disposed) != 0)
        {
            // The connection died before it was marked connected, so MarkDisposed did not count it.
            RecordDisconnectOnce();
        }

        _telemetryMetricCollector?.RecordConnectionCreated();

        LogConnected(_host, _port);
    }

    internal static async ValueTask DisposeFailedTlsStreamAsync(SslStream sslStream)
    {
        try
        {
            await sslStream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup must not replace the TLS handshake exception.
        }
    }

    private async ValueTask<(Socket Socket, string TargetHost)> ConnectSocketAsync(CancellationToken cancellationToken)
    {
        if (_options.Proxy is { } proxy)
        {
            return await ConnectViaProxyAsync(proxy, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<ClientDnsEndpoint> endpoints;
        try
        {
            endpoints = await _options.DnsResolver
                .ResolveAsync(_host, _port, _options.ClientDnsLookup, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new DnsResolutionException(_host, _port, ex);
        }

        if (endpoints.Count == 0)
        {
            throw new DnsResolutionException(
                _host,
                _port,
                new SocketException((int)SocketError.HostNotFound));
        }

        Exception? lastException = null;
        foreach (ClientDnsEndpoint endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Socket socket = CreateSocket(endpoint.Address.AddressFamily);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(endpoint.Address, endpoint.Port), cancellationToken)
                    .ConfigureAwait(false);

                _options.DnsResolver.MarkSuccessful(_host, _port, _options.ClientDnsLookup, endpoint.Address);
                return (socket, endpoint.TargetHost);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastException = ex;
            }
        }

        if (lastException is not null)
        {
            ExceptionDispatchInfo.Capture(lastException).Throw();
        }

        throw new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>
    /// Dials the SOCKS5 proxy and asks it to CONNECT to the broker by name, so broker DNS is
    /// resolved by the proxy. Returns the broker hostname as the TLS target so SNI and certificate
    /// validation see the broker, not the proxy; <see cref="TlsConfig.TargetHost"/> still wins.
    /// </summary>
    private async ValueTask<(Socket Socket, string TargetHost)> ConnectViaProxyAsync(
        ProxyConfig proxy,
        CancellationToken cancellationToken)
    {
        // The CONNECT request encodes the port as 16 bits. Reject what IPEndPoint would reject on the
        // direct path instead of letting an unchecked cast wrap it to a different port.
        ArgumentOutOfRangeException.ThrowIfNegative(_port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_port, IPEndPoint.MaxPort);

        // Fail unsendable credentials as authentication errors before contacting the proxy. The
        // handshake revalidates them, since NetworkCredential can change during setup.
        proxy.GetCredentials(out _, out _);

        IReadOnlyList<ClientDnsEndpoint> endpoints;
        try
        {
            endpoints = await _options.DnsResolver
                .ResolveAsync(proxy.Host, proxy.Port, _options.ClientDnsLookup, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Proxy DNS is a transport failure, not an unresolved bootstrap broker.
            throw new IOException($"DNS resolution failed for proxy '{proxy.Host}:{proxy.Port}'.", ex);
        }

        if (endpoints.Count == 0)
        {
            throw new IOException(
                $"DNS resolution failed for proxy '{proxy.Host}:{proxy.Port}'.",
                new SocketException((int)SocketError.HostNotFound));
        }

        Exception? lastException = null;
        foreach (ClientDnsEndpoint endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // CreateSocket keeps the configured buffer sizes, NoDelay and TCP keepalive on the
            // proxy leg, which is the only socket this process owns for the broker connection.
            Socket socket = CreateSocket(endpoint.Address.AddressFamily);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(endpoint.Address, endpoint.Port), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastException = ex;
                continue;
            }

            // Different proxy backends can have different connectivity to the broker. Transport,
            // protocol and CONNECT reply failures can be specific to this address, so try the next
            // one and only prefer an address once its handshake succeeds. Authentication failures
            // remain terminal rather than retrying the same credentials against every backend.
            try
            {
                await Socks5Handshake.ConnectAsync(socket, proxy, _host, _port, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException
                && !cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                lastException = ex;
                continue;
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            _options.DnsResolver.MarkSuccessful(proxy.Host, proxy.Port, _options.ClientDnsLookup, endpoint.Address);
            return (socket, _host);
        }

        if (lastException is not null)
        {
            ExceptionDispatchInfo.Capture(lastException).Throw();
        }

        throw new SocketException((int)SocketError.HostNotFound);
    }

    private Socket CreateSocket(AddressFamily addressFamily)
    {
        var socket = new Socket(addressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };

        if (_options.SendBufferSize > 0)
        {
            socket.SendBufferSize = _options.SendBufferSize;
        }

        if (_options.ReceiveBufferSize > 0)
        {
            socket.ReceiveBufferSize = _options.ReceiveBufferSize;
        }

        ConfigureTcpKeepAlive(socket);

        return socket;
    }

    public ValueTask<TResponse> SendAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken = default)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return SendAsyncCore<TRequest, TResponse>(request, apiVersion, requireReady: true, cancellationToken);
    }

    internal ValueTask<TResponse> SendWithTelemetryAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request, short apiVersion, ClientTelemetryMetricCollector collector,
        CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return _telemetryMetricCollector is null
            ? SendAsyncCore<TRequest, TResponse, TelemetryObservation>(request, apiVersion,
                requireReady: true, new TelemetryObservation(collector), cancellationToken)
            : SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
    }

    internal ValueTask<TResponse> SendWithTelemetryAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request, short apiVersion, ClientTelemetryMetricCollector collector,
        Action requestWriteStarted, CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return _telemetryMetricCollector is null
            ? SendAsyncCore<TRequest, TResponse, TelemetryWriteObservation>(request, apiVersion,
                requireReady: true, new TelemetryWriteObservation(
                    TelemetryWriteObservationState.Rent(collector, requestWriteStarted)), cancellationToken)
            : ((IKafkaRequestWriteObserverConnection)this).SendWithWriteObservationAsync<TRequest, TResponse>(
                request, apiVersion, requestWriteStarted, cancellationToken);
    }

    /// <summary>
    /// Sends a request whose write stays bounded by <paramref name="cancellationToken"/> until the
    /// frame is fully written; only then does <see cref="KafkaRequestWriteContext.ResponseCancellationToken"/>
    /// take over, bounding the wait for the response. Telemetry goes to the connection's own
    /// collector, or else to <paramref name="collector"/>.
    /// </summary>
    internal ValueTask<TResponse> SendWithResponseCancellationAfterWriteAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request, short apiVersion, ClientTelemetryMetricCollector? collector,
        KafkaRequestWriteContext context, CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return SendAsyncCore<TRequest, TResponse, ResponseCancellationAfterWriteObservation>(request, apiVersion,
            requireReady: true, new ResponseCancellationAfterWriteObservation(collector, context), cancellationToken);
    }

    internal ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithTelemetryAfterWriteAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request, short apiVersion, ClientTelemetryMetricCollector collector,
        Action requestWriteStarted, CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return _telemetryMetricCollector is null
            ? SendPipelinedAfterWriteCoreAsync<TRequest, TResponse, TelemetryWriteObservation>(request,
                apiVersion, callerOwnsTimeout: false, new TelemetryWriteObservation(
                    TelemetryWriteObservationState.Rent(collector, requestWriteStarted)), cancellationToken)
            : ((IKafkaRequestWriteObserverConnection)this).SendPipelinedWithWriteObservationAfterWriteAsync<TRequest, TResponse>(
                request, apiVersion, requestWriteStarted, cancellationToken);
    }

    internal ClientTelemetryMetricCollector? GetTelemetryMetricCollector<TRequest>(
        TRequest request, ClientTelemetryMetricCollector? supplied = null)
    {
        return _telemetryMetricCollector ?? supplied ?? (request as IClientTelemetrySource)?.TelemetryMetricCollector;
    }

    /// <summary>
    /// Returns a start timestamp only when a subscribed metric reads this request's latency;
    /// zero otherwise, so unrequested telemetry costs no clock read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetTelemetryStartTimestamp<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        ClientTelemetryMetricCollector? collector)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return collector is not null &&
            collector.ShouldRecordRequestLatency(KafkaMessageMetadata<TRequest, TResponse>.ApiKey)
            ? Stopwatch.GetTimestamp()
            : 0;
    }

    private void RecordClientTelemetry<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(ClientTelemetryMetricCollector? collector,
        TResponse response, short apiVersion, long started)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        if (collector is null)
        {
            return;
        }

        // Zero means no subscribed metric read this request's latency when it was sent.
        if (started != 0)
        {
            collector.RecordRequestLatency(BrokerId, started, KafkaMessageMetadata<TRequest, TResponse>.ApiKey);
        }

        // Owned pools record throttle through BrokerThrottleState. A shared pool
        // has no collector there; attribute this response to its logical client.
        if (_telemetryMetricCollector is null && BrokerThrottlePolicy.ShouldClientThrottle(
                KafkaMessageMetadata<TRequest, TResponse>.ApiKey, apiVersion))
        {
            collector.RecordBrokerThrottle(KafkaMessageMetadata<TRequest, TResponse>.GetThrottleTimeMs(response));
        }
    }

    ValueTask<TResponse> IKafkaRequestWriteObserverConnection.SendWithWriteObservationAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        Action requestWriteStarted,
        CancellationToken cancellationToken)
    {
        return SendAsyncCore<TRequest, TResponse>(
            request,
            apiVersion,
            requireReady: true,
            cancellationToken,
            requestWriteStarted);
    }

    ValueTask<TResponse> IKafkaRequestAfterWriteCancellationConnection.SendWithResponseCancellationAfterWriteAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request, short apiVersion, KafkaRequestWriteContext context,
        CancellationToken cancellationToken)
    {
        return SendWithResponseCancellationAfterWriteAsync<TRequest, TResponse>(request, apiVersion,
            collector: null, context, cancellationToken);
    }

    ValueTask<TResponse> IKafkaRequestCancellationConnection.SendWithResponseCancellationAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request, short apiVersion, KafkaRequestWriteContext context,
        CancellationToken cancellationToken)
    {
        return SendAsyncCore<TRequest, TResponse, CancellationObservation>(request, apiVersion,
            requireReady: true, new CancellationObservation(context), cancellationToken);
    }

    private ValueTask<TResponse> SendAsyncCore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        bool requireReady,
        CancellationToken cancellationToken,
        Action? requestWriteStarted = null)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return SendAsyncCore<TRequest, TResponse, WriteObservation>(request, apiVersion,
            requireReady, new WriteObservation(requestWriteStarted), cancellationToken);
    }

    // Each observation struct contains one reference, preserving the ordinary async state's
    // existing callback slot. Constrained calls avoid boxing; shared control callbacks use pooled state.
    private interface IRequestObservation
    {
        void Release();
        ClientTelemetryMetricCollector? TelemetryMetricCollector
        {
            get;
        }
        bool IsReauthentication
        {
            get;
        }
        Action? WriteStartedCallback
        {
            get;
        }
        CancellationToken AfterWriteStarts(CancellationToken cancellationToken);
        CancellationToken WhileWriting(CancellationToken cancellationToken);
    }

    private readonly struct WriteObservation(Action? callback) : IRequestObservation
    {
        public void Release()
        {
        }
        public ClientTelemetryMetricCollector? TelemetryMetricCollector => null;
        public bool IsReauthentication => false;
        public Action? WriteStartedCallback => callback;
        public CancellationToken AfterWriteStarts(CancellationToken cancellationToken)
        {
            return cancellationToken;
        }
        public CancellationToken WhileWriting(CancellationToken cancellationToken)
        {
            return AfterWriteStarts(cancellationToken);
        }
    }

    private readonly struct CancellationObservation(KafkaRequestWriteContext context) : IRequestObservation
    {
        public void Release()
        {
        }
        public ClientTelemetryMetricCollector? TelemetryMetricCollector => null;
        public bool IsReauthentication => false;
        public Action? WriteStartedCallback => context.WriteStartedCallback;
        public CancellationToken AfterWriteStarts(CancellationToken cancellationToken)
        {
            return context.ResponseCancellationToken;
        }
        public CancellationToken WhileWriting(CancellationToken cancellationToken)
        {
            return AfterWriteStarts(cancellationToken);
        }
    }

    // Control-path only (a consumer's close leave), so it carries two references. Unlike
    // CancellationObservation, the caller's token keeps bounding the frame write; the response
    // token only takes over once the frame is on the wire.
    private readonly struct ResponseCancellationAfterWriteObservation(
        ClientTelemetryMetricCollector? collector, KafkaRequestWriteContext context) : IRequestObservation
    {
        public void Release()
        {
        }
        public ClientTelemetryMetricCollector? TelemetryMetricCollector => collector;
        public bool IsReauthentication => false;
        public Action? WriteStartedCallback => context.WriteStartedCallback;
        public CancellationToken AfterWriteStarts(CancellationToken cancellationToken)
        {
            return context.ResponseCancellationToken;
        }
        public CancellationToken WhileWriting(CancellationToken cancellationToken)
        {
            return cancellationToken;
        }
    }

    private readonly struct ReauthenticationObservation(Action? callback) : IRequestObservation
    {
        public void Release()
        {
        }
        public ClientTelemetryMetricCollector? TelemetryMetricCollector => null;
        public bool IsReauthentication => true;
        public Action? WriteStartedCallback => callback;
        public CancellationToken AfterWriteStarts(CancellationToken cancellationToken)
        {
            return cancellationToken;
        }
        public CancellationToken WhileWriting(CancellationToken cancellationToken)
        {
            return AfterWriteStarts(cancellationToken);
        }
    }

    private readonly struct TelemetryObservation(ClientTelemetryMetricCollector collector) : IRequestObservation
    {
        public void Release()
        {
        }
        public ClientTelemetryMetricCollector? TelemetryMetricCollector => collector;
        public bool IsReauthentication => false;
        public Action? WriteStartedCallback => null;
        public CancellationToken AfterWriteStarts(CancellationToken cancellationToken)
        {
            return cancellationToken;
        }
        public CancellationToken WhileWriting(CancellationToken cancellationToken)
        {
            return AfterWriteStarts(cancellationToken);
        }
    }

    private readonly struct TelemetryWriteObservation(TelemetryWriteObservationState state) : IRequestObservation
    {
        public void Release()
        {
            state.Return();
        }
        public ClientTelemetryMetricCollector? TelemetryMetricCollector => state.Collector;
        public bool IsReauthentication => false;
        public Action? WriteStartedCallback => state.Callback;
        public CancellationToken AfterWriteStarts(CancellationToken cancellationToken)
        {
            return cancellationToken;
        }
        public CancellationToken WhileWriting(CancellationToken cancellationToken)
        {
            return AfterWriteStarts(cancellationToken);
        }
    }

    // Every SendAsync suspends on the response, so pool the state machine box instead of
    // allocating one per request. Runtime Async would ignore the builder.
    [RuntimeAsyncMethodGeneration(false)]
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<TResponse> SendAsyncCore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse,
        TObservation>(
        TRequest request,
        short apiVersion,
        bool requireReady,
        TObservation observation,
        CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
        where TObservation : struct, IRequestObservation
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KafkaConnection));
            }

            if (Volatile.Read(ref _retirementState) >= 2)
            {
                throw new ObjectDisposedException(nameof(KafkaConnection), "Connection has been retired");
            }

            if (requireReady ? !IsConnected : !(_socket?.Connected ?? false))
            {
                throw new ConnectionClosedBeforeSendException();
            }

            await _brokerThrottleState.WaitAsync(cancellationToken, _pendingRequestSlotCts.Token)
                .ConfigureAwait(false);

            if (_reauthenticationGate is not null && !observation.IsReauthentication)
            {
                await _reauthenticationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                using TrackedOperation operation = TrackOperation();

                if (requireReady ? !IsConnected : !(_socket?.Connected ?? false))
                {
                    throw new ConnectionClosedBeforeSendException();
                }

                Touch();
                short headerVersion = KafkaMessageMetadata<TRequest, TResponse>.GetRequestHeaderVersion(apiVersion);
                short responseHeaderVersion = KafkaMessageMetadata<TRequest, TResponse>.GetResponseHeaderVersion(apiVersion);

                await ReservePendingRequestSlotAsync(cancellationToken).ConfigureAwait(false);
                PooledPendingRequest pending = _pendingRequestPool.Rent();
                int correlationId;
                try
                {
                    IResponseMemoryPool? responseMemoryPool = request is FetchRequest fetchRequest
                        ? fetchRequest.ResponseMemoryPool
                        : null;
                    pending.Initialize(
                        responseHeaderVersion,
                        cancellationToken,
                        registerCancellation: false,
                        checkCrcs: request is FetchRequest { CheckCrcs: true },
                        maxDecompressedBatchBytes: request is FetchRequest fetch
                            ? fetch.MaxDecompressedBatchBytes
                            : RecordBatch.DefaultMaxDecompressedBatchBytes,
                        responseMemoryPool: responseMemoryPool,
                        admissionConnection: this);
                    correlationId = AddPendingRequest(pending);
                }
                catch
                {
                    ReleasePendingRequestSlot();
                    _pendingRequestPool.Return(pending);
                    throw;
                }

                ThrowIfDisposedAfterAddingPendingRequest(pending, correlationId);

                try
                {
                    ClientTelemetryMetricCollector? telemetryCollector =
                        GetTelemetryMetricCollector(request, observation.TelemetryMetricCollector);
                    long telemetryStartTimestamp = GetTelemetryStartTimestamp<TRequest, TResponse>(telemetryCollector);

                    // Write phase
                    LogSendingRequest(KafkaMessageMetadata<TRequest, TResponse>.ApiKey, correlationId, apiVersion, _host, _port);

                    await PreSerializeAndWriteCoreAsync<TRequest, TResponse, TObservation>(
                            request,
                            correlationId,
                            apiVersion,
                            headerVersion,
                            callerOwnsTimeout: false,
                            observation,
                            // A handshake request is part of a connection attempt, not measured here.
                            requireReady ? pending : null,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (requireReady)
                    {
                        RecordRequest(KafkaMessageMetadata<TRequest, TResponse>.ApiKey);
                    }

                    LogRequestSentWaitingForResponse(correlationId);

                    cancellationToken = observation.AfterWriteStarts(cancellationToken);

                    // Response phase: await response with timeout and parse
                    TResponse response = await AwaitAndParseResponseAsync<TRequest, TResponse>(
                        pending, correlationId, apiVersion, callerOwnsTimeout: false, cancellationToken).ConfigureAwait(false);
                    TouchSuccessful();
                    RecordClientTelemetry<TRequest, TResponse>(
                        telemetryCollector, response, apiVersion, telemetryStartTimestamp);
                    return response;
                }
                catch (Exception ex)
                {
                    // A handshake request is part of a connection attempt, which the pool counts.
                    if (requireReady)
                    {
                        RecordRequestFailure(ex, cancellationToken);
                    }

                    // Clean up pending request on any failure (write lock cancelled, write failed,
                    // or response error). AwaitAndParseResponseAsync has its own finally that also
                    // tries TryRemove — the second attempt harmlessly returns false.
                    if (TryRemovePendingRequest(pending, correlationId))
                    {
                        _pendingRequestPool.Return(pending);
                    }

                    throw;
                }
            }
            finally
            {
                if (_reauthenticationGate is not null && !observation.IsReauthentication)
                {
                    _reauthenticationGate.Exit();
                }
            }
        }
        finally
        {
            observation.Release();
        }
    }

    private async ValueTask<KafkaConnectionCapabilities> NegotiateCapabilitiesAsync(
        CancellationToken cancellationToken)
    {
        const short BroadlyCompatibleApiVersionsVersion = 3;
        ExpectedBrokerIdentity? expectedIdentity = _metadataClusterIdentity?.GetExpectedBrokerIdentity(BrokerId);
        var request = new ApiVersionsRequest
        {
            ClientSoftwareName = "dekaf",
            ClientSoftwareVersion = typeof(KafkaConnection).Assembly.GetName().Version?.ToString() ?? "0.0.0",
            ClusterId = expectedIdentity?.ClusterId,
            NodeId = expectedIdentity?.NodeId ?? -1
        };

        // KIP-1242: with a known identity, send the newest version (which carries ClusterId and
        // NodeId) directly, like Java's NetworkClient, and fall back on UNSUPPORTED_VERSION.
        // When this broker, or failing that any connection to the cluster, reported an older
        // maximum, start there: a pre-KIP-1242 broker skips the fallback, and a server that
        // drops the connection on an unknown version is never sent one. Without an identity,
        // the broadly-compatible v3 probe avoids a fallback round trip on older brokers.
        short initialVersion = BroadlyCompatibleApiVersionsVersion;
        if (expectedIdentity is not null)
        {
            initialVersion = ApiVersionsRequest.HighestSupportedVersion;
            if (_metadataClusterIdentity!.TryGetApiVersionsMaxVersion(BrokerId, out short knownMaxVersion)
                && knownMaxVersion >= ApiVersionsRequest.LowestSupportedVersion
                && knownMaxVersion < initialVersion)
            {
                initialVersion = knownMaxVersion;
            }
        }

        ApiVersionsResponse response;
        try
        {
            response = await SendAsyncCore<ApiVersionsRequest, ApiVersionsResponse>(
                request,
                initialVersion,
                requireReady: false,
                cancellationToken).ConfigureAwait(false);

            ThrowIfRebootstrapRequired(response);

            if (response.ErrorCode == ErrorCode.UnsupportedVersion)
            {
                short retryVersion = GetApiVersionsRetryVersion(response, initialVersion);
                response = await SendAsyncCore<ApiVersionsRequest, ApiVersionsResponse>(
                    request,
                    retryVersion,
                    requireReady: false,
                    cancellationToken).ConfigureAwait(false);

                ThrowIfRebootstrapRequired(response);

                if (response.ErrorCode == ErrorCode.UnsupportedVersion)
                {
                    throw new BrokerVersionException(
                        $"Broker {_host}:{_port} rejected ApiVersions fallback v{retryVersion}; " +
                        "negotiation is limited to one retry.");
                }
            }

            var capabilities = KafkaConnectionCapabilities.Create(response);
            if (_metadataClusterIdentity is not null)
            {
                RecordApiVersionsMaxVersion(_metadataClusterIdentity, response);
            }

            return capabilities;
        }
        catch (TimeoutException ex)
        {
            throw new KafkaException(
                ErrorCode.RequestTimedOut,
                $"ApiVersions negotiation timed out for {_host}:{_port}",
                ex);
        }
    }

    private void RecordApiVersionsMaxVersion(
        MetadataClusterIdentity identity,
        ApiVersionsResponse response)
    {
        foreach (ApiVersion apiVersion in response.ApiKeys)
        {
            if (apiVersion.ApiKey == ApiKey.ApiVersions)
            {
                identity.RecordApiVersionsMaxVersion(BrokerId, apiVersion.MaxVersion);
                return;
            }
        }
    }

    private void ThrowIfRebootstrapRequired(ApiVersionsResponse response)
    {
        if (response.ErrorCode != ErrorCode.RebootstrapRequired)
        {
            return;
        }

        _metadataClusterIdentity?.RequestRebootstrap();
        throw new KafkaException(
            ErrorCode.RebootstrapRequired,
            $"Broker {_host}:{_port} rejected the expected cluster or node identity",
            isRetriable: true);
    }

    private short GetApiVersionsRetryVersion(ApiVersionsResponse response, short rejectedVersion)
    {
        ApiVersion? brokerRange = null;
        foreach (ApiVersion apiVersion in response.ApiKeys)
        {
            if (apiVersion.ApiKey != ApiKey.ApiVersions)
            {
                continue;
            }

            if (brokerRange is not null)
            {
                throw new BrokerVersionException(
                    $"Broker {_host}:{_port} returned duplicate ApiVersions ranges in an " +
                    "UNSUPPORTED_VERSION response.");
            }

            brokerRange = apiVersion;
        }

        if (brokerRange is not { } range || range.MinVersion > range.MaxVersion)
        {
            throw new BrokerVersionException(
                $"Broker {_host}:{_port} returned no valid ApiVersions range in an " +
                "UNSUPPORTED_VERSION response.");
        }

        if (!ApiVersionNegotiator.TryNegotiate(
                range.MinVersion,
                range.MaxVersion,
                ApiVersionsRequest.LowestSupportedVersion,
                ApiVersionsRequest.HighestSupportedVersion,
                out short retryVersion))
        {
            throw new BrokerVersionException(
                $"Broker {_host}:{_port} supports ApiVersions [{range.MinVersion}, {range.MaxVersion}], " +
                $"but Dekaf supports [{ApiVersionsRequest.LowestSupportedVersion}, " +
                $"{ApiVersionsRequest.HighestSupportedVersion}].");
        }

        if (retryVersion == rejectedVersion)
        {
            throw new BrokerVersionException(
                $"Broker {_host}:{_port} rejected ApiVersions v{retryVersion} but reported it as supported.");
        }

        return retryVersion;
    }

    public ValueTask SendFireAndForgetAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken = default)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return SendFireAndForgetCoreAsync<TRequest, TResponse>(request, apiVersion, callerOwnsTimeout: false, cancellationToken);
    }

    /// <summary>
    /// Fire-and-forget overload that skips the per-write CancellationTokenSource rent and
    /// CancellationTokenRegistration allocation. The caller's token must already carry a
    /// timeout (e.g. BrokerSender's SendTimeout).
    /// </summary>
    /// <remarks>
    /// The caller's token MUST be exclusively a timeout token (e.g., from a CancellationTokenSource
    /// configured with only CancelAfter). Do NOT pass a linked user-cancellation token;
    /// use the standard Send methods instead, which correctly distinguish timeout from explicit cancellation.
    /// BrokerSender's token is also linked to its shutdown, which it identifies through
    /// <c>ProduceRequest.SenderShutdownToken</c>.
    /// If the token does not carry a timeout, flush operations may block indefinitely.
    /// </remarks>
    public ValueTask SendFireAndForgetWithCallerTimeoutAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken = default)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return SendFireAndForgetCoreAsync<TRequest, TResponse>(request, apiVersion, callerOwnsTimeout: true, cancellationToken);
    }

    private async ValueTask SendFireAndForgetCoreAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        bool callerOwnsTimeout,
        CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConnection));
        }

        if (Volatile.Read(ref _retirementState) >= 2)
        {
            throw new ObjectDisposedException(nameof(KafkaConnection), "Connection has been retired");
        }

        if (!IsConnected)
        {
            throw new ConnectionClosedBeforeSendException();
        }

        await _brokerThrottleState.WaitAsync(cancellationToken, _pendingRequestSlotCts.Token)
            .ConfigureAwait(false);

        if (_reauthenticationGate is not null)
        {
            await _reauthenticationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using TrackedOperation operation = TrackOperation();

            if (!IsConnected)
            {
                throw new ConnectionClosedBeforeSendException();
            }

            Touch();
            int correlationId = NextCorrelationId();
            short headerVersion = KafkaMessageMetadata<TRequest, TResponse>.GetRequestHeaderVersion(apiVersion);

            // Don't register a pending request - we won't receive a response

            LogSendingFireAndForgetRequest(KafkaMessageMetadata<TRequest, TResponse>.ApiKey, correlationId, apiVersion, _host, _port);

            try
            {
                await PreSerializeAndWriteAsync<TRequest, TResponse>(request, correlationId, apiVersion, headerVersion, cancellationToken, callerOwnsTimeout)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RecordRequestFailure(ex, cancellationToken);
                throw;
            }

            RecordRequest(KafkaMessageMetadata<TRequest, TResponse>.ApiKey);
            TouchSuccessful();
            LogFireAndForgetRequestSent(correlationId);
        }
        finally
        {
            if (_reauthenticationGate is not null)
            {
                _reauthenticationGate.Exit();
            }
        }
    }

    public Task<TResponse> SendPipelinedAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken = default)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return SendPipelinedCoreAsync<TRequest, TResponse>(
            request,
            apiVersion,
            callerOwnsTimeout: false,
            cancellationToken);
    }

    /// <summary>
    /// Pipelined overload that skips the per-write CancellationTokenSource rent and
    /// CancellationTokenRegistration allocation. The caller's token must already carry a
    /// timeout (e.g. BrokerSender's SendTimeout).
    /// </summary>
    /// <remarks>
    /// The caller's token MUST be exclusively a timeout token (e.g., from a CancellationTokenSource
    /// configured with only CancelAfter). Do NOT pass a linked user-cancellation token;
    /// use the standard Send methods instead, which correctly distinguish timeout from explicit cancellation.
    /// If the token does not carry a timeout, flush operations may block indefinitely.
    /// </remarks>
    public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken = default)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return SendPipelinedCoreAsync<TRequest, TResponse>(
            request,
            apiVersion,
            callerOwnsTimeout: true,
            cancellationToken);
    }

    ValueTask<PipelinedResponse<TResponse>> IKafkaPipelinedWriteCompletionConnection.SendPipelinedAfterWriteAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken)
    {
        return SendPipelinedAfterWriteCoreAsync<TRequest, TResponse>(
            request,
            apiVersion,
            callerOwnsTimeout: false,
            cancellationToken);
    }

    ValueTask<PipelinedResponse<TResponse>>
        IKafkaRequestWriteObserverConnection.SendPipelinedWithWriteObservationAfterWriteAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
            TRequest request,
            short apiVersion,
            Action requestWriteStarted,
            CancellationToken cancellationToken)
    {
        return SendPipelinedAfterWriteCoreAsync<TRequest, TResponse>(
            request,
            apiVersion,
            callerOwnsTimeout: false,
            cancellationToken,
            requestWriteStarted);
    }

    ValueTask<PipelinedResponse<TResponse>>
        IKafkaPipelinedWriteCompletionConnection.SendPipelinedWithCallerTimeoutAfterWriteAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken)
    {
        return SendPipelinedAfterWriteCoreAsync<TRequest, TResponse>(
            request,
            apiVersion,
            callerOwnsTimeout: true,
            cancellationToken);
    }

    [RuntimeAsyncMethodGeneration(false)]
    private async Task<TResponse> SendPipelinedCoreAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        bool callerOwnsTimeout,
        CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        PipelinedResponse<TResponse> responseTask = await SendPipelinedAfterWriteCoreAsync<TRequest, TResponse>(
            request,
            apiVersion,
            callerOwnsTimeout,
            cancellationToken).ConfigureAwait(false);

        return await responseTask.AsValueTask().ConfigureAwait(false);
    }

    private ValueTask<PipelinedResponse<TResponse>> SendPipelinedAfterWriteCoreAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request, short apiVersion, bool callerOwnsTimeout,
        CancellationToken cancellationToken, Action? requestWriteStarted = null)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return SendPipelinedAfterWriteCoreAsync<TRequest, TResponse, WriteObservation>(request,
            apiVersion, callerOwnsTimeout, new WriteObservation(requestWriteStarted), cancellationToken);
    }

    private async ValueTask<PipelinedResponse<TResponse>> SendPipelinedAfterWriteCoreAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse,
        TObservation>(
        TRequest request, short apiVersion, bool callerOwnsTimeout,
        TObservation observation, CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
        where TObservation : struct, IRequestObservation
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KafkaConnection));
            }

            if (Volatile.Read(ref _retirementState) >= 2)
            {
                throw new ObjectDisposedException(nameof(KafkaConnection), "Connection has been retired");
            }

            if (!IsConnected)
            {
                throw new ConnectionClosedBeforeSendException();
            }

            await _brokerThrottleState.WaitAsync(cancellationToken, _pendingRequestSlotCts.Token)
                .ConfigureAwait(false);

            // Admission covers the write only; the response completes separately.
            // Waiting for a long fetch response here would delay the reauthentication drain.
            if (_reauthenticationGate is not null)
            {
                await _reauthenticationGate.EnterAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                using TrackedOperation operation = TrackOperation();

                if (!IsConnected)
                {
                    throw new ConnectionClosedBeforeSendException();
                }

                Touch();
                short headerVersion = KafkaMessageMetadata<TRequest, TResponse>.GetRequestHeaderVersion(apiVersion);
                short responseHeaderVersion = KafkaMessageMetadata<TRequest, TResponse>.GetResponseHeaderVersion(apiVersion);

                await ReservePendingRequestSlotAsync(cancellationToken).ConfigureAwait(false);
                PooledPendingRequest pending = _pendingRequestPool.Rent();
                int correlationId;
                try
                {
                    IResponseMemoryPool? responseMemoryPool = request is FetchRequest fetchRequest
                        ? fetchRequest.ResponseMemoryPool
                        : null;
                    // The pipelined wrapper performs bounded internal parsing, then only signals the
                    // sender. Resume it in the receive dispatch frame to avoid a ThreadPool round trip.
                    pending.Initialize(
                        responseHeaderVersion,
                        cancellationToken,
                        registerCancellation: false,
                        checkCrcs: request is FetchRequest { CheckCrcs: true },
                        maxDecompressedBatchBytes: request is FetchRequest fetch
                            ? fetch.MaxDecompressedBatchBytes
                            : RecordBatch.DefaultMaxDecompressedBatchBytes,
                        runContinuationsAsynchronously: false,
                        responseMemoryPool: responseMemoryPool,
                        admissionConnection: this);
                    correlationId = AddPendingRequest(pending);
                }
                catch
                {
                    ReleasePendingRequestSlot();
                    _pendingRequestPool.Return(pending);
                    throw;
                }

                ThrowIfDisposedAfterAddingPendingRequest(pending, correlationId);

                try
                {
                    ClientTelemetryMetricCollector? telemetryCollector =
                        GetTelemetryMetricCollector(request, observation.TelemetryMetricCollector);
                    long telemetryStartTimestamp = GetTelemetryStartTimestamp<TRequest, TResponse>(telemetryCollector);

                    await PreSerializeAndWriteCoreAsync<TRequest, TResponse, TObservation>(
                            request,
                            correlationId,
                            apiVersion,
                            headerVersion,
                            callerOwnsTimeout,
                            observation,
                            pending,
                            cancellationToken)
                        .ConfigureAwait(false);

                    RecordRequest(KafkaMessageMetadata<TRequest, TResponse>.ApiKey);

                    return PooledPipelinedResponse<TRequest, TResponse>.Rent(
                        this,
                        pending,
                        correlationId,
                        apiVersion,
                        callerOwnsTimeout,
                        telemetryStartTimestamp,
                        telemetryCollector,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    RecordRequestFailure(ex, cancellationToken);

                    // On failure, ensure we clean up the pending request
                    if (TryRemovePendingRequest(pending, correlationId))
                    {
                        _pendingRequestPool.Return(pending);
                    }

                    throw;
                }
            }
            finally
            {
                if (_reauthenticationGate is not null)
                {
                    _reauthenticationGate.Exit();
                }
            }
        }
        finally
        {
            observation.Release();
        }
    }

    private void CompletePipelinedResponse(
        PooledPendingRequest pending,
        int correlationId,
        bool responseReceived)
    {
        if (!TryRemovePendingRequest(pending, correlationId))
        {
            return;
        }

        _pendingRequestPool.Return(pending);
        if (!responseReceived)
        {
            _cancelledCorrelationIds.TryAdd(correlationId);
        }
    }

    internal static int GetPipelinedResponsePoolCount<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>()
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return PooledPipelinedResponse<TRequest, TResponse>.ApproximatePoolCount;
    }

    internal static Action? PipelinedResponseBeforePublishTestHook;
    internal static Action? PendingRequestDrainStartedTestHook;

    private sealed class PooledPipelinedResponse<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse> :
        IPipelinedResponseSource<TResponse>,
        IPipelinedResponseExternalOwnership
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        private const int MaxPoolSize = 256;
        // Readiness bits of _returnState. ConsumerReady also means the consumer is done
        // (it read the result, or an abandoned consumer's result was discarded);
        // ConsumerAbandoned without ConsumerReady means the completion still has to discard it.
        private const int CompletionReady = 1;
        private const int ConsumerReady = 2;
        private const int ExternalOwnerRetained = 4;
        private const int ExternalOwnerReady = 8;
        private const int ConsumerAbandoned = 16;
        private const int ReturnReady = CompletionReady | ConsumerReady;
        private const int ReturnReadinessMask = 0xff;
        private const int ReturnGenerationShift = 8;
        private const int MaxOwnershipGeneration = 0x00ff_ffff;

        private static readonly Reservoir.ObjectPool<
            PooledPipelinedResponse<TRequest, TResponse>,
            PoolPolicy> s_pool = new(MaxPoolSize);
        private static int s_poolCount;

        // The pending request already enters this completion from an asynchronous callback.
        // Resume the internal response consumer inline to avoid a second ThreadPool hop;
        // _returnState prevents pooling until this completion frame exits. Producer
        // delivery sources still dispatch application continuations asynchronously.
        private ManualResetValueTaskSourceCore<TResponse> _core;
        private static readonly Action<object?> s_completePendingResponse =
            static state => ((PooledPipelinedResponse<TRequest, TResponse>)state!).CompletePendingResponse();

        // Fetch and ShareFetch responses keep their buffer after parsing, so they cannot be
        // parsed from the connection's receive buffer.
        private static bool ParsesResponseInPlace =>
            KafkaMessageMetadata<TRequest, TResponse>.ApiKey is not (ApiKey.Fetch or ApiKey.ShareFetch);
        private KafkaConnection? _connection;
        private PooledPendingRequest? _pending;
        private ValueTask<PooledResponseBuffer> _pendingTask;
        private CancellationToken _cancellationToken;
        private int _correlationId;
        private short _apiVersion;
        private bool _callerOwnsTimeout;
        private bool _canceled;
        private long _telemetryStartTimestamp;
        private ClientTelemetryMetricCollector? _telemetryMetricCollector;
        private int _ownershipGeneration;
        // Packs a non-wrapping per-source generation with readiness and consumer-state bits.
        // External release validates generation and claims ownership in one CAS, preventing
        // pool-reset ABA races. A consumed response costs one CAS on the completion side and
        // one on the consumer side. The source is retired before its 24-bit generation can wrap.
        private int _returnState;

        private PooledPipelinedResponse()
        {
        }

        internal static int ApproximatePoolCount => Volatile.Read(ref s_poolCount);

        public static PipelinedResponse<TResponse> Rent(
            KafkaConnection connection,
            PooledPendingRequest pending,
            int correlationId,
            short apiVersion,
            bool callerOwnsTimeout,
            long telemetryStartTimestamp,
            ClientTelemetryMetricCollector? telemetryMetricCollector,
            CancellationToken cancellationToken)
        {
            PooledPipelinedResponse<TRequest, TResponse> operation = s_pool.Rent();
            Interlocked.Decrement(ref s_poolCount);

            operation.Initialize(
                connection,
                pending,
                correlationId,
                apiVersion,
                callerOwnsTimeout,
                telemetryStartTimestamp,
                telemetryMetricCollector,
                cancellationToken);
            return new PipelinedResponse<TResponse>(
                operation,
                operation._core.Version,
                operation._ownershipGeneration);
        }

        private void Initialize(
            KafkaConnection connection,
            PooledPendingRequest pending,
            int correlationId,
            short apiVersion,
            bool callerOwnsTimeout,
            long telemetryStartTimestamp,
            ClientTelemetryMetricCollector? telemetryMetricCollector,
            CancellationToken cancellationToken)
        {
            _connection = connection;
            _pending = pending;
            _correlationId = correlationId;
            _apiVersion = apiVersion;
            _callerOwnsTimeout = callerOwnsTimeout;
            _telemetryStartTimestamp = telemetryStartTimestamp;
            _telemetryMetricCollector = telemetryMetricCollector;
            _cancellationToken = cancellationToken;
            _canceled = false;
            _returnState = PackReturnState(_ownershipGeneration, readiness: 0);
            connection.LogWaitingForResponse(correlationId);

            if (callerOwnsTimeout && cancellationToken.CanBeCanceled)
            {
                pending.RegisterCancellation(cancellationToken);
            }
            else
            {
                pending.ArmDeadline(connection.GetRequestDeadlineTimestamp(), cancellationToken);
            }

            _pendingTask = pending.AsValueTask();
            if (_pendingTask.IsCompleted)
            {
                CompletePendingResponse();
            }
            else
            {
                pending.OnCompletedInline(s_completePendingResponse, this, ParsesResponseInPlace);
            }
        }

        private void CompletePendingResponse()
        {
            KafkaConnection connection = _connection!;
            PooledPendingRequest pending = _pending!;
            bool responseReceived = false;
            TResponse response = default!;
            Exception? exception = null;

            try
            {
                PooledResponseBuffer pooledBuffer = _pendingTask.GetAwaiter().GetResult();
                responseReceived = true;
                connection.LogResponseReceived(_correlationId);

                response = ParsePipelinedResponseCore<TRequest, TResponse>(
                    pooledBuffer,
                    _apiVersion,
                    pending.CheckCrcs,
                    pending.MaxDecompressedBatchBytes,
                    pending.TakeResponseMemoryReservation());
                connection.ObserveBrokerThrottle<TRequest, TResponse>(response, _apiVersion);
                connection.RecordRequestDuration(KafkaMessageMetadata<TRequest, TResponse>.ApiKey, pending);

                connection.TouchSuccessful();
                connection.RecordClientTelemetry<TRequest, TResponse>(
                    _telemetryMetricCollector, response, _apiVersion, _telemetryStartTimestamp);
            }
            catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
            {
                if (_callerOwnsTimeout)
                {
                    connection.RecordRequestFailure(BrokerMetrics.ErrorTimeout);
                }

                exception = _callerOwnsTimeout
                    ? connection.CreateResponseTimeoutException(
                        KafkaMessageMetadata<TRequest, TResponse>.ApiKey,
                        _correlationId)
                    : new OperationCanceledException(_cancellationToken);
            }
            catch (OperationCanceledException canceledException)
            {
                // A closing connection cancels its pending requests too; only the deadline is a timeout.
                if (pending.TimedOut)
                {
                    connection.RecordRequestFailure(BrokerMetrics.ErrorTimeout);
                }
                else
                {
                    connection.RecordRequestFailure(canceledException, _cancellationToken);
                }

                exception = connection.CreateResponseTimeoutException(
                    KafkaMessageMetadata<TRequest, TResponse>.ApiKey,
                    _correlationId);
            }
            catch (Exception responseException)
            {
                connection.RecordRequestFailure(responseException, _cancellationToken);
                exception = responseException;
            }
            finally
            {
                pending.DisposeRegistration();
                connection.CompletePipelinedResponse(pending, _correlationId, responseReceived);
            }

            short token = _core.Version;
            Volatile.Read(ref PipelinedResponseBeforePublishTestHook)?.Invoke();
            if (exception is null)
            {
                _core.SetResult(response);
            }
            else
            {
                _canceled = exception is OperationCanceledException;
                _core.SetException(exception);
            }

            // One CAS marks the completion ready and, when the consumer abandoned the response
            // first, claims the consumer side too. Until CompletionReady is set nothing can pool
            // this source, so discarding the abandoned result before the CAS is safe; an abandon
            // that lands after the CAS sees CompletionReady and discards the result itself.
            int state = Volatile.Read(ref _returnState);
            while (true)
            {
                int readiness = GetReturnReadiness(state);
                int signal = CompletionReady;
                if ((readiness & (ConsumerAbandoned | ConsumerReady)) == ConsumerAbandoned)
                {
                    DiscardResult(token);
                    signal |= ConsumerReady;
                }

                int observed = Interlocked.CompareExchange(ref _returnState, state | signal, state);
                if (observed == state)
                {
                    ReturnIfReady(state, state | signal);
                    return;
                }

                state = observed;
            }
        }

        private void DiscardResult(short token)
        {
            try
            {
                _ = _core.GetResult(token);
            }
            catch
            {
                // Abandoned callers intentionally discard terminal errors.
            }
        }

        public void Abandon(short token)
        {
            if (token != _core.Version)
            {
                return;
            }

            int state = Volatile.Read(ref _returnState);
            while (true)
            {
                int readiness = GetReturnReadiness(state);
                if ((readiness & (ConsumerAbandoned | ConsumerReady)) != 0)
                {
                    return;
                }

                // A published completion leaves the result to the consumer: discard it here.
                // Otherwise the completion discards it when it signals CompletionReady.
                int signal = ConsumerAbandoned;
                if ((readiness & CompletionReady) != 0)
                {
                    DiscardResult(token);
                    signal |= ConsumerReady;
                }

                int observed = Interlocked.CompareExchange(ref _returnState, state | signal, state);
                if (observed == state)
                {
                    ReturnIfReady(state, state | signal);
                    return;
                }

                state = observed;
            }
        }

        public bool TryRetainExternalOwner(int generation)
        {
            int state = Volatile.Read(ref _returnState);
            while (GetReturnGeneration(state) == generation)
            {
                int readiness = GetReturnReadiness(state);
                if ((readiness & (ConsumerReady | ExternalOwnerRetained)) != 0)
                {
                    return false;
                }

                int observed = Interlocked.CompareExchange(
                    ref _returnState,
                    state | ExternalOwnerRetained,
                    state);
                if (observed == state)
                {
                    return true;
                }

                state = observed;
            }

            return false;
        }

        public bool TryReleaseExternalOwner(int generation)
        {
            int state = Volatile.Read(ref _returnState);
            while (GetReturnGeneration(state) == generation)
            {
                int readiness = GetReturnReadiness(state);
                if ((readiness & ExternalOwnerRetained) == 0
                    || (readiness & ExternalOwnerReady) != 0)
                {
                    return false;
                }

                int updated = state | ExternalOwnerReady;
                int observed = Interlocked.CompareExchange(ref _returnState, updated, state);
                if (observed == state)
                {
                    ReturnIfReady(state, updated);
                    return true;
                }

                state = observed;
            }

            return false;
        }

        private void ReturnIfReady(int previousState, int state)
        {
            int previous = GetReturnReadiness(previousState);
            int readiness = GetReturnReadiness(state);
            int required = ReturnReady;
            if ((readiness & ExternalOwnerRetained) != 0)
            {
                required |= ExternalOwnerReady;
            }

            if ((previous & required) != required && (readiness & required) == required)
            {
                ReturnToPool();
            }
        }

        private void SignalConsumerReady()
        {
            int state = Volatile.Read(ref _returnState);
            while ((GetReturnReadiness(state) & (ConsumerAbandoned | ConsumerReady)) == 0)
            {
                int observed = Interlocked.CompareExchange(ref _returnState, state | ConsumerReady, state);
                if (observed == state)
                {
                    ReturnIfReady(state, state | ConsumerReady);
                    return;
                }

                state = observed;
            }
        }

        private static int PackReturnState(int generation, int readiness)
        {
            return unchecked(generation << ReturnGenerationShift) | readiness;
        }

        private static int GetReturnGeneration(int state)
        {
            return (int)((uint)state >> ReturnGenerationShift);
        }

        private static int GetReturnReadiness(int state)
        {
            return state & ReturnReadinessMask;
        }

        private void ReturnToPool()
        {
            s_pool.Return(this);
            // Reservoir invokes Destroy synchronously when capacity rejects this return.
            // Increment after Return balances both retained and rejected objects.
            Interlocked.Increment(ref s_poolCount);
        }

        private bool TryResetForPooling()
        {
            _connection = null;
            _pending = null;
            _pendingTask = default;
            _cancellationToken = default;
            _correlationId = 0;
            _apiVersion = 0;
            _callerOwnsTimeout = false;
            _canceled = false;
            _telemetryStartTimestamp = 0;
            _telemetryMetricCollector = null;

            if (_ownershipGeneration == MaxOwnershipGeneration)
            {
                return false;
            }

            _core.Reset();
            _ownershipGeneration++;
            _returnState = PackReturnState(_ownershipGeneration, readiness: 0);
            return true;
        }

        private readonly struct PoolPolicy
            : Reservoir.IPooledObjectDestroyPolicy<
                PooledPipelinedResponse<TRequest, TResponse>>,
              Reservoir.INonThrowingResetPolicy
        {
            public PooledPipelinedResponse<TRequest, TResponse> Create()
            {
                // Rent decrements after Reservoir returns, so count misses as transient retained
                // entries to keep the diagnostic count at zero for newly created operations.
                Interlocked.Increment(ref s_poolCount);
                return new PooledPipelinedResponse<TRequest, TResponse>();
            }

            public bool TryReset(PooledPipelinedResponse<TRequest, TResponse> operation)
            {
                return operation.TryResetForPooling();
            }

            public void Destroy(PooledPipelinedResponse<TRequest, TResponse> operation)
            {
                Interlocked.Decrement(ref s_poolCount);
            }
        }

        TResponse IValueTaskSource<TResponse>.GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                SignalConsumerReady();
            }
        }

        ValueTaskSourceStatus IValueTaskSource<TResponse>.GetStatus(short token)
        {
            ValueTaskSourceStatus status = _core.GetStatus(token);
            return _canceled && status == ValueTaskSourceStatus.Faulted
                ? ValueTaskSourceStatus.Canceled
                : status;
        }

        void IValueTaskSource<TResponse>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
        }
    }

    /// <summary>
    /// Awaits the response for a pending request, applies timeout, and parses the response.
    /// Shared between SendAsync and SendPipelinedAsync.
    /// </summary>
    [RuntimeAsyncMethodGeneration(false)]
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<TResponse> AwaitAndParseResponseAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        PooledPendingRequest pending,
        int correlationId,
        short apiVersion,
        bool callerOwnsTimeout,
        CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        bool responseReceived = false;
        try
        {
            LogWaitingForResponse(correlationId);

            PooledResponseBuffer pooledBuffer;
            if (callerOwnsTimeout && cancellationToken.CanBeCanceled)
            {
                pending.RegisterCancellation(cancellationToken);
                try
                {
                    pooledBuffer = await pending.AsValueTask().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw CreateResponseTimeoutException(KafkaMessageMetadata<TRequest, TResponse>.ApiKey, correlationId);
                }
                finally
                {
                    pending.DisposeRegistration();
                }
            }
            else
            {
                pending.ArmDeadline(GetRequestDeadlineTimestamp(), cancellationToken);

                try
                {
                    pooledBuffer = await pending.AsValueTask().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (OperationCanceledException) when (pending.TimedOut)
                {
                    throw CreateResponseTimeoutException(KafkaMessageMetadata<TRequest, TResponse>.ApiKey, correlationId);
                }
                finally
                {
                    pending.DisposeRegistration();
                }
            }

            responseReceived = true;

            LogResponseReceived(correlationId);

            TResponse response = ParsePipelinedResponseCore<TRequest, TResponse>(
                pooledBuffer,
                apiVersion,
                pending.CheckCrcs,
                pending.MaxDecompressedBatchBytes,
                pending.TakeResponseMemoryReservation());
            ObserveBrokerThrottle<TRequest, TResponse>(response, apiVersion);
            RecordRequestDuration(KafkaMessageMetadata<TRequest, TResponse>.ApiKey, pending);
            return response;
        }
        finally
        {
            CompletePipelinedResponse(pending, correlationId, responseReceived);
        }
    }

    // Tests and the ShareFetch decoding benchmark bind this signature by reflection in both the
    // baseline and the candidate revision; the connection passes the batch limit through the core.
    private static TResponse ParsePipelinedResponse<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        PooledResponseBuffer pooledBuffer,
        short apiVersion,
        bool checkCrcs,
        IResponseMemoryReservation? reservation)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return ParsePipelinedResponseCore<TRequest, TResponse>(
            pooledBuffer,
            apiVersion,
            checkCrcs,
            RecordBatch.DefaultMaxDecompressedBatchBytes,
            reservation);
    }

    private static TResponse ParsePipelinedResponseCore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        PooledResponseBuffer pooledBuffer,
        short apiVersion,
        bool checkCrcs,
        int maxDecompressedBatchBytes,
        IResponseMemoryReservation? reservation)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        ApiKey apiKey = KafkaMessageMetadata<TRequest, TResponse>.ApiKey;
        // Managed unpooled ShareFetch views already keep their array alive. Only
        // pooled storage or an active budget reservation needs a retained owner.
        if (apiKey == ApiKey.Fetch || (apiKey == ApiKey.ShareFetch && (pooledBuffer.IsPooled || reservation is not null)))
        {
            return ParseFetchResponse<TRequest, TResponse>(
                pooledBuffer,
                apiVersion,
                checkCrcs,
                reservation,
                maxDecompressedBatchBytes);
        }

        try
        {
            var reader = new KafkaProtocolReader(pooledBuffer.Data);
            return KafkaMessageMetadata<TRequest, TResponse>.ReadResponse(ref reader, apiVersion);
        }
        finally
        {
            pooledBuffer.Dispose();
            reservation?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ObserveBrokerThrottle<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TResponse response,
        short apiVersion)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        int throttleTimeMs = KafkaMessageMetadata<TRequest, TResponse>.GetThrottleTimeMs(response);
        if (BrokerThrottlePolicy.ShouldClientThrottle(
                KafkaMessageMetadata<TRequest, TResponse>.ApiKey,
                apiVersion))
        {
            _brokerThrottleState.Observe(throttleTimeMs);
        }

        // The policy decides who waits. Older versions report a delay the broker already applied,
        // and the client was throttled either way.
        if (throttleTimeMs > 0)
        {
            BrokerMetrics.RecordThrottle(GetMetricBrokerId(), _clientId, throttleTimeMs);
        }
    }

    internal static TResponse ParseFetchResponse<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        PooledResponseBuffer pooledBuffer,
        short apiVersion,
        bool checkCrcs = false,
        IResponseMemoryReservation? reservation = null,
        int maxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        if (typeof(TResponse) == typeof(ShareFetchResponse))
        {
            return (TResponse)(object)ParseShareFetchResponse(pooledBuffer, apiVersion, reservation);
        }

        PooledResponseMemory memoryOwner = pooledBuffer.TransferOwnership(reservation);
        var fetchReservation = reservation as global::Dekaf.Consumer.FetchBufferMemoryReservation;
        using ResponseParsingContext.ParsingScope parsingScope = ResponseParsingContext.SetPooledMemory(
            memoryOwner,
            checkCrcs,
            maxDecompressedBatchBytes,
            fetchReservation?.DecompressedBudget);

        try
        {
            var reader = new KafkaProtocolReader(pooledBuffer.Data);
            TResponse response = KafkaMessageMetadata<TRequest, TResponse>.ReadResponse(ref reader, apiVersion);

            if (ResponseParsingContext.WasMemoryUsed)
            {
                IPooledMemory? takenMemory = ResponseParsingContext.TakePooledMemory();
                if (response is FetchResponse fetchResponse && takenMemory is not null)
                {
                    fetchResponse.PooledMemoryOwner = takenMemory;
                }
                else
                {
                    takenMemory?.Dispose();
                }
            }
            else
            {
                memoryOwner.Dispose();
            }

            return response;
        }
        catch
        {
            memoryOwner.Dispose();
            throw;
        }
    }

    private static ShareFetchResponse ParseShareFetchResponse(
        PooledResponseBuffer pooledBuffer, short apiVersion, IResponseMemoryReservation? reservation)
    {
        bool transferred = false;
        try
        {
            var reader = new KafkaProtocolReader(pooledBuffer.Data);
            var response = (ShareFetchResponse)ShareFetchResponse.Read(ref reader, apiVersion);
            if (reader.HasBorrowedMemory)
            {
                response.PooledMemoryOwner = pooledBuffer.TransferOwnership(reservation);
                transferred = true;
            }

            return response;
        }
        finally
        {
            if (!transferred)
            {
                pooledBuffer.Dispose();
                reservation?.Dispose();
            }
        }
    }

    private int GetMetricBrokerId()
    {
        return BrokerId >= 0 || _brokerIdResolver is null ? BrokerId : _brokerIdResolver(_host, _port);
    }

    private void RecordRequestFailure(Exception exception, CancellationToken callerCancellationToken)
    {
        if (exception is OperationCanceledException && callerCancellationToken.IsCancellationRequested)
        {
            return;
        }

        string? errorType = BrokerMetrics.ClassifyRequestFailure(
            exception,
            (DisconnectReason)Volatile.Read(ref _disconnectReason));
        if (errorType is not null)
        {
            RecordRequestFailure(errorType);
        }
    }

    private void RecordRequestFailure(string errorType)
    {
        BrokerMetrics.RecordRequestFailure(GetMetricBrokerId(), _clientId, errorType);
    }

    private void RecordRequest(ApiKey apiKey)
    {
        // Checked here so an unobserved request does not resolve a bootstrap connection's broker.
        if (BrokerMetrics.Requests.Enabled)
        {
            BrokerMetrics.RecordRequest(GetMetricBrokerId(), _clientId, apiKey);
        }
    }

    private void RecordRequestDuration(ApiKey apiKey, PooledPendingRequest pending)
    {
        long elapsedTicks = pending.ResponseElapsedTicks;
        if (elapsedTicks >= 0)
        {
            BrokerMetrics.RecordRequestDuration(
                GetMetricBrokerId(), _clientId, apiKey, (double)elapsedTicks / Stopwatch.Frequency);
        }
    }

    private void RecordDisconnectOnce()
    {
        if (Interlocked.Exchange(ref _disconnectRecorded, 1) == 0)
        {
            var reason = (DisconnectReason)Volatile.Read(ref _disconnectReason);
            BrokerMetrics.RecordDisconnect(GetMetricBrokerId(), _clientId, reason);
            if (_stateObserver is { } observer)
            {
                lock (_stateReportGate)
                {
                    if (Interlocked.Exchange(ref _stateReport, 2) == 1)
                    {
                        observer.OnConnectionClosed(GetMetricBrokerId(), _host, _port, reason);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Sets the observer told when this connection opens and closes. Set before
    /// <see cref="ConnectAsync(CancellationToken)"/>; once per connection.
    /// </summary>
    internal void SetStateObserver(IConnectionStateObserver? observer)
    {
        _stateObserver = observer;
    }

    private void ReportOpened()
    {
        if (_stateObserver is not { } observer)
        {
            return;
        }

        // A close that already ran leaves 2, and one that runs later waits for this open to be
        // reported, so the observer never sees a close first or an open after the close.
        lock (_stateReportGate)
        {
            if (Interlocked.CompareExchange(ref _stateReport, 1, 0) == 0)
            {
                observer.OnConnectionOpened(GetMetricBrokerId(), _host, _port);
            }
        }
    }

    /// <summary>Attributes the coming disposal to the idle reaper.</summary>
    internal void MarkIdleClose()
    {
        Volatile.Write(ref _idleClose, 1);
    }

    private TimeoutException CreateResponseTimeoutException(ApiKey apiKey, int correlationId)
    {
        return new($"Request {apiKey} (correlation {correlationId}) timed out after {_options.RequestTimeout.TotalSeconds}s waiting for response from {_host}:{_port}");
    }

    /// <summary>
    /// Serializes a request (size prefix + header + body) directly into a pooled buffer,
    /// outside the write lock. Returns the rented array and the number of valid bytes.
    /// The caller must return the array to <see cref="ArrayPool{T}.Shared"/> after use.
    /// </summary>
    /// <remarks>
    /// Serialization runs outside the write lock to reduce lock hold time. The request is
    /// serialized directly into the rented array (starting at offset 4 to reserve space for
    /// the size prefix), eliminating the intermediate copy through a thread-local buffer.
    /// The ArrayPool rent/return is per-request to the broker (per-batch for produce, per-fetch
    /// for consume), so the overhead is negligible.
    /// </remarks>
    private (byte[] Buffer, int Length) PreSerializeRequest<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        int correlationId,
        short apiVersion,
        short headerVersion)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        // Serialize directly into a rented array at offset 4 (reserving space for the size
        // prefix). The array is written to the stream as is, under the write lock.
        // SaslAuthenticate carries credentials: clear every array the writer hands back,
        // including the smaller one it replaces when the request outgrows it.
        using var writer = RentedBufferWriter.Rent(
            GetPreSerializeInitialCapacity<TResponse>(request),
            MessageSizePrefixLength,
            clearOnRelease: KafkaMessageMetadata<TRequest, TResponse>.ApiKey == ApiKey.SaslAuthenticate);

        var bodyWriter = new KafkaProtocolWriter(writer);
        var header = new RequestHeader
        {
            ApiKey = KafkaMessageMetadata<TRequest, TResponse>.ApiKey,
            ApiVersion = apiVersion,
            CorrelationId = correlationId,
            ClientId = _clientId,
            HeaderVersion = headerVersion
        };

        header.Write(ref bodyWriter);
        request.Write(ref bodyWriter, apiVersion);

        // Backpatch the 4-byte size prefix at the start of the rented array.
        // DetachBuffer transfers ownership to the caller; Dispose becomes a no-op.
        (byte[] rentedArray, int totalLength) = writer.DetachBuffer();
        BinaryPrimitives.WriteInt32BigEndian(rentedArray, bodyWriter.BytesWritten);

        return (rentedArray, totalLength);
    }

    internal static int GetPreSerializeInitialCapacity<TResponse>(IKafkaRequest<TResponse> request)
        where TResponse : IKafkaResponse
    {
        if (request is not IKafkaRequestBodySizeHint { RequestBodySizeHint: > 0 } sizeHint)
        {
            return DefaultPreSerializeInitialCapacity;
        }

        long hintedCapacity = Math.Min(
            (long)Array.MaxLength - MessageSizePrefixLength,
            (long)sizeHint.RequestBodySizeHint + RequestHeaderSizeSlack);

        return Math.Max(DefaultPreSerializeInitialCapacity, (int)hintedCapacity);
    }

    /// <summary>
    /// Pre-serializes a request outside the write lock, then acquires the lock to write
    /// the pre-serialized bytes and flush. This minimizes lock hold time by keeping
    /// CPU-bound serialization out of the critical section.
    /// </summary>
    private ValueTask PreSerializeAndWriteAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        int correlationId,
        short apiVersion,
        short headerVersion,
        CancellationToken cancellationToken,
        bool callerOwnsTimeout = false,
        Action? requestWriteStarted = null)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        return PreSerializeAndWriteCoreAsync<TRequest, TResponse, WriteObservation>(request,
            correlationId, apiVersion, headerVersion, callerOwnsTimeout,
            new WriteObservation(requestWriteStarted), measuredRequest: null, cancellationToken);
    }

    private async ValueTask PreSerializeAndWriteCoreAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse,
        TObservation>(
        TRequest request,
        int correlationId,
        short apiVersion,
        short headerVersion,
        bool callerOwnsTimeout,
        TObservation observation,
        PooledPendingRequest? measuredRequest,
        CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
        where TObservation : struct, IRequestObservation
    {
        if (!_isTls
            && _socket is not null
            && request is ProduceRequest produceRequest
            && TryPreSerializeSegmentedProduceRequest(
                produceRequest,
                correlationId,
                apiVersion,
                headerVersion,
                out SegmentedFrame segmentedFrame))
        {
            var queuedSegmentedFrame = QueuedFrame.Segmented(segmentedFrame, measuredRequest);
            bool mustWriteSegmented;
            try
            {
                mustWriteSegmented = await AcquireWriteLockOrQueueFrameAsync(
                        queuedSegmentedFrame,
                        observation.WriteStartedCallback,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Not written, or a queued frame whose gathered send failed and aborted the
                // connection: either way the buffers are still this writer's to return.
                segmentedFrame.Return();
                throw;
            }

            if (!mustWriteSegmented)
            {
                // Another writer's gathered send wrote the frame.
                segmentedFrame.Return();
                return;
            }

            // Marked by this writer, not inside the write: an abandoned write can still be running
            // when the pending request is back in its pool.
            queuedSegmentedFrame.Pending?.MarkWriteStarted();
            ValueTask segmentedWrite = HasQueuedFrameWrites
                ? WriteCoalescedFramesHoldingLockAsync(queuedSegmentedFrame, observation.WriteStartedCallback)
                : WriteSegmentedFrameHoldingLockAsync(
                    segmentedFrame,
                    observation.WriteStartedCallback);
            if (segmentedWrite.IsCompletedSuccessfully)
            {
                segmentedWrite.GetAwaiter().GetResult();
                return;
            }

            await AwaitBorrowedFrameWriteAsync(
                    segmentedWrite.AsTask(),
                    correlationId,
                    callerOwnsTimeout,
                    observation.WhileWriting(cancellationToken),
                    produceRequest.SenderShutdownToken)
                .ConfigureAwait(false);
            return;
        }

        (byte[] serializedArray, int serializedLength) = PreSerializeRequest<TRequest, TResponse>(request, correlationId, apiVersion, headerVersion);
        bool clearSerializedArray = KafkaMessageMetadata<TRequest, TResponse>.ApiKey == ApiKey.SaslAuthenticate;
        var queuedFrame = QueuedFrame.Contiguous(
            serializedArray, serializedLength, clearSerializedArray, measuredRequest);
        bool mustWrite;
        try
        {
            mustWrite = await AcquireWriteLockOrQueueFrameAsync(
                    queuedFrame,
                    observation.WriteStartedCallback,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Lock never acquired: no bytes written, or a queued frame whose gathered send failed
            // and aborted the connection. The buffer is still this writer's to return.
            DekafPools.SerializationBuffers.Return(serializedArray, clearArray: clearSerializedArray);
            throw;
        }

        if (!mustWrite)
        {
            // Another writer's gathered send wrote the frame.
            DekafPools.SerializationBuffers.Return(serializedArray, clearArray: clearSerializedArray);
            return;
        }

        // From here the frame write owns both the lock and the buffer; the write releases them
        // itself so a timed-out caller can abandon the wait without cancelling the socket write
        // mid-frame (see AwaitFrameWriteAsync).
        queuedFrame.Pending?.MarkWriteStarted();
        ValueTask write = HasQueuedFrameWrites
            ? WriteCoalescedFramesHoldingLockAsync(queuedFrame, observation.WriteStartedCallback)
            : WriteFrameHoldingLockAsync(
                serializedArray,
                serializedLength,
                clearSerializedArray,
                observation.WriteStartedCallback);
        if (write.IsCompletedSuccessfully)
        {
            // The socket accepted the whole frame synchronously: nothing to time out or abandon.
            write.GetAwaiter().GetResult();
            return;
        }

        // The write suspended (or faulted). Only this rare path needs a Task: the timeout,
        // abandonment and abort observers each await the write.
        await AwaitFrameWriteAsync(write.AsTask(), correlationId, callerOwnsTimeout,
            observation.WhileWriting(cancellationToken),
            (request as ProduceRequest)?.SenderShutdownToken ?? CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Frames a <see cref="ProduceRequest"/> for a scatter/gather write in one pass. Request,
    /// topic and partition framing and every record batch header go into one small metadata
    /// buffer; batch payloads of at least <see cref="MinimumScatterGatherPayloadLength"/> bytes
    /// stay in their own buffers and are referenced as separate segments, so the frame never
    /// copies them. Smaller payloads are copied into the metadata buffer, since an extra iovec
    /// costs more than a short copy. Returns false, with nothing rented, when a batch has no
    /// pre-encoded or pre-compressed records or when no payload reaches the threshold; the caller
    /// then falls back to <see cref="PreSerializeRequest{TRequest, TResponse}"/>.
    /// </summary>
    internal bool TryPreSerializeSegmentedProduceRequest(
        ProduceRequest request,
        int correlationId,
        short apiVersion,
        short headerVersion,
        out SegmentedFrame frame)
    {
        frame = default;
        bool hasScatterGatherPayload = false;
        int metadataPayloadLength = 0;
        int topicCount = request.TopicEntryCount;
        for (int t = 0; t < topicCount; t++)
        {
            ProduceRequestTopicData topic = request.GetTopicEntry(t);
            int partitionCount = topic.PartitionEntryCount;
            for (int p = 0; p < partitionCount; p++)
            {
                ProduceRequestPartitionData partition = topic.GetPartitionEntry(p);
                IReadOnlyList<RecordBatch> batches = partition.Records;
                for (int b = 0; b < batches.Count; b++)
                {
                    RecordBatch batch = batches[b];
                    if (!batch.CanWriteSegmented(partition.Compression))
                    {
                        return false;
                    }

                    int encodedSize = batch.GetEncodedSize(partition.Compression);
                    if (encodedSize - RecordBatch.TotalBatchHeaderSize >= MinimumScatterGatherPayloadLength)
                    {
                        hasScatterGatherPayload = true;
                        metadataPayloadLength += RecordBatch.TotalBatchHeaderSize;
                    }
                    else
                    {
                        // Short payloads are copied into the metadata buffer with their header.
                        metadataPayloadLength += encodedSize;
                    }
                }
            }
        }

        // A frame whose payloads would all be copied gains nothing from scatter/gather.
        if (!hasScatterGatherPayload)
        {
            return false;
        }

        var builder = new SegmentedFrameBuilder(
            RentedBufferWriter.Rent(
                Math.Max(SegmentedProduceMetadataInitialCapacity, metadataPayloadLength + RequestHeaderSizeSlack),
                MessageSizePrefixLength));
        try
        {
            RentedBufferWriter metadataWriter = builder.Metadata;
            var writer = new KafkaProtocolWriter(metadataWriter);
            var header = new RequestHeader
            {
                ApiKey = ApiKey.Produce,
                ApiVersion = apiVersion,
                CorrelationId = correlationId,
                ClientId = _clientId,
                HeaderVersion = headerVersion
            };

            header.Write(ref writer);
            int headerLength = writer.BytesWritten;

            bool flexible = ProduceRequest.IsFlexibleVersion(apiVersion);
            if (flexible)
            {
                writer.WriteCompactNullableString(request.TransactionalId);
            }
            else
            {
                writer.WriteString(request.TransactionalId);
            }

            writer.WriteInt16(request.Acks);
            writer.WriteInt32(request.TimeoutMs);
            WriteArrayLength(ref writer, topicCount, flexible);
            for (int t = 0; t < topicCount; t++)
            {
                ProduceRequestTopicData topic = request.GetTopicEntry(t);
                if (apiVersion >= ProduceRequest.TopicIdVersion)
                {
                    writer.WriteUuid(topic.TopicId);
                }
                else if (flexible)
                {
                    writer.WriteCompactString(topic.Name);
                }
                else
                {
                    writer.WriteString(topic.Name);
                }

                int partitionCount = topic.PartitionEntryCount;
                WriteArrayLength(ref writer, partitionCount, flexible);
                for (int p = 0; p < partitionCount; p++)
                {
                    ProduceRequestPartitionData partition = topic.GetPartitionEntry(p);
                    WriteSegmentedPartition(ref writer, ref builder, partition, flexible);
                    if (flexible)
                    {
                        writer.WriteEmptyTaggedFields(); // partition
                    }
                }

                if (flexible)
                {
                    writer.WriteEmptyTaggedFields(); // topic
                }
            }

            if (flexible)
            {
                writer.WriteEmptyTaggedFields(); // request
            }

            int bodyLength = writer.BytesWritten - headerLength;
            if (request.RequestBodySizeHint > 0 && bodyLength != request.RequestBodySizeHint)
            {
                throw new KafkaException(
                    ErrorCode.CorruptMessage,
                    $"PRODUCE segmented body mismatch: size hint {request.RequestBodySizeHint} but serialized {bodyLength} bytes.");
            }

            frame = builder.Complete(checked(MessageSizePrefixLength + writer.BytesWritten));
            return true;
        }
        catch
        {
            builder.Abandon();
            throw;
        }
    }

    private static void WriteArrayLength(ref KafkaProtocolWriter writer, int count, bool flexible)
    {
        if (flexible)
        {
            writer.WriteUnsignedVarInt(checked(count + 1));
        }
        else
        {
            writer.WriteInt32(count);
        }
    }

    private static void WriteSegmentedPartition(
        ref KafkaProtocolWriter writer,
        ref SegmentedFrameBuilder builder,
        ProduceRequestPartitionData partition,
        bool flexible)
    {
        writer.WriteInt32(partition.Index);

        IReadOnlyList<RecordBatch> batches = partition.Records;
        CompressionType compression = partition.Compression;
        int recordsLength = 0;
        for (int b = 0; b < batches.Count; b++)
        {
            recordsLength = checked(recordsLength + batches[b].GetEncodedSize(compression));
        }

        if (flexible)
        {
            writer.WriteUnsignedVarInt(checked(recordsLength + 1));
        }
        else
        {
            writer.WriteInt32(recordsLength);
        }

        int actualRecordsLength = 0;
        for (int b = 0; b < batches.Count; b++)
        {
            RecordBatch batch = batches[b];
            if (!batch.TryWriteSegmentedHeader(builder.Metadata, compression, out ReadOnlySequence<byte> encodedRecords))
            {
                throw new KafkaException(
                    ErrorCode.CorruptMessage,
                    $"PRODUCE segmented framing lost the encoded records of a batch for partition {partition.Index}.");
            }

            builder.AppendPayload(encodedRecords);
            actualRecordsLength = checked(actualRecordsLength + RecordBatch.TotalBatchHeaderSize + (int)encodedRecords.Length);
        }

        if (actualRecordsLength != recordsLength)
        {
            // A batch changed between the size pass and the framing pass; the declared length no
            // longer matches the bytes the frame references. Fail before it reaches the wire.
            throw new KafkaException(
                ErrorCode.CorruptMessage,
                $"PRODUCE segmented framing mismatch for partition {partition.Index}: " +
                $"declared records length {recordsLength} but segmented headers and records total " +
                $"{actualRecordsLength} bytes across {batches.Count} batch(es).");
        }

        writer.AddBytesWritten(recordsLength);
    }

    /// <summary>
    /// Writes a pre-framed segmented request while holding the write lock, then releases the lock
    /// and returns the frame's metadata and segment buffers. Like
    /// <see cref="WriteFrameHoldingLockAsync"/>, the socket write is not cancellable.
    /// </summary>
    private async ValueTask WriteSegmentedFrameHoldingLockAsync(
        SegmentedFrame frame,
        Action? requestWriteStarted = null)
    {
        SocketScatterGatherSender? sender = null;
        bool senderClaimed = false;
        try
        {
            Socket socket = _socket ?? throw new InvalidOperationException("Not connected");
            if (_stream is null)
            {
                throw new InvalidOperationException("Not connected");
            }

            // _writeLock already serializes writers, so this only fails once disposal has claimed
            // the sender. Disposal leaves an active sender to this writer (see DisposeCoreAsync).
            if (Volatile.Read(ref _disposed) != 0
                || Interlocked.CompareExchange(
                    ref _scatterGatherSenderState,
                    ScatterGatherSenderActive,
                    ScatterGatherSenderIdle) != ScatterGatherSenderIdle)
            {
                throw new ObjectDisposedException(nameof(KafkaConnection));
            }

            senderClaimed = true;
            sender = _scatterGatherSender ??= new SocketScatterGatherSender(frame.SegmentCount);
            sender.EnsurePendingSegmentCapacity(frame.SegmentCount);
            List<ArraySegment<byte>> pendingSegments = sender.PendingSegments;
            for (int i = 0; i < frame.SegmentCount; i++)
            {
                pendingSegments.Add(frame.GetSegment(i));
            }

            requestWriteStarted?.Invoke();
            sender.BeginPendingSend();
            while (sender.HasPendingSegments)
            {
                sender.LoadSendWindow();
                int bytesSent = await sender.SendAsync(socket).ConfigureAwait(false);
                if (bytesSent <= 0)
                {
                    throw new IOException("Socket closed while writing a Kafka request frame.");
                }

                sender.ConsumeSentBytes(bytesSent);
            }
        }
        catch
        {
            AbortConnection(DisconnectReason.IoError);
            throw;
        }
        finally
        {
            // Release the claim even when creating the sender threw, so a failed construction
            // does not leave every later segmented write rejected as disposed.
            if (senderClaimed)
            {
                if (sender is not null)
                {
                    sender.Segments.Clear();
                    sender.PendingSegments.Clear();
                }

                if (Interlocked.CompareExchange(
                        ref _scatterGatherSenderState,
                        ScatterGatherSenderIdle,
                        ScatterGatherSenderActive) == ScatterGatherSenderDisposed)
                {
                    sender?.Dispose();
                }
            }

            frame.Return();
            ReleaseWriteLock();
        }
    }

    /// <summary>
    /// Writes one complete frame while holding the write lock, then releases the lock and
    /// returns the serialization buffer. The socket write is deliberately not cancellable:
    /// cancelling the underlying <see cref="Stream"/> write
    /// mid-frame can leave a partial frame on the wire, desyncing the outgoing stream so the
    /// broker misparses it (broker-side InvalidRequestException on PRODUCE followed by a socket
    /// close). Callers that time out abandon the await instead (<see cref="AwaitFrameWriteAsync"/>);
    /// the frame finishes in the background and the connection stays frame-aligned and usable.
    /// </summary>
    private async ValueTask WriteFrameHoldingLockAsync(
        byte[] serializedData,
        int length,
        bool clearArray,
        Action? requestWriteStarted = null)
    {
        try
        {
            if (_stream is null)
            {
                throw new InvalidOperationException("Not connected");
            }

            // A previous write on this connection may have faulted mid-frame, leaving the
            // outgoing stream misaligned. Writers already queued on _writeLock must not append
            // another frame to a poisoned stream.
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KafkaConnection));
            }

            requestWriteStarted?.Invoke();
            await _stream.WriteAsync(serializedData.AsMemory(0, length), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The write faulted (or the connection was already unusable): part of the frame may
            // have been transmitted, so the outgoing stream can no longer be trusted.
            AbortConnection(DisconnectReason.IoError);
            throw;
        }
        finally
        {
            DekafPools.SerializationBuffers.Return(serializedData, clearArray: clearArray);
            ReleaseWriteLock();
        }
    }

    /// <summary>
    /// Awaits a frame write with timeout/cancellation semantics. On timeout or caller
    /// cancellation the wait is abandoned — never cancelled — so the frame either completes in
    /// the background (connection stays usable; a transient broker stall no longer tears the
    /// connection down) or faults (connection aborts). A background observer gives an abandoned
    /// write one further request timeout to finish before forcibly aborting the connection to
    /// unblock a socket write stuck on a dead broker.
    /// </summary>
    private ValueTask AwaitFrameWriteAsync(
        Task writeTask,
        int correlationId,
        bool callerOwnsTimeout,
        CancellationToken cancellationToken,
        CancellationToken shutdownToken)
    {
        return callerOwnsTimeout
            ? AwaitCallerTimedFrameWriteAsync(
                writeTask, correlationId, payloadIsBorrowed: false, cancellationToken, shutdownToken)
            : AwaitFrameWriteCoreAsync(
                writeTask, correlationId, payloadIsBorrowed: false, cancellationToken);
    }

    private ValueTask AwaitBorrowedFrameWriteAsync(
        Task writeTask,
        int correlationId,
        bool callerOwnsTimeout,
        CancellationToken cancellationToken,
        CancellationToken shutdownToken)
    {
        return callerOwnsTimeout
            ? AwaitCallerTimedFrameWriteAsync(
                writeTask, correlationId, payloadIsBorrowed: true, cancellationToken, shutdownToken)
            : AwaitFrameWriteCoreAsync(
                writeTask, correlationId, payloadIsBorrowed: true, cancellationToken);
    }

    /// <summary>
    /// Waits for a write whose deadline is in the caller's token (e.g. BrokerSender's
    /// SendTimeout), which avoids the WaitAsync timer allocation. That token also fires when the
    /// sender shuts down; <paramref name="shutdownToken"/> tells the two apart, so a shutdown is
    /// neither reported nor counted as a broker timeout.
    /// </summary>
    private async ValueTask AwaitCallerTimedFrameWriteAsync(
        Task writeTask,
        int correlationId,
        bool payloadIsBorrowed,
        CancellationToken cancellationToken,
        CancellationToken shutdownToken)
    {
#if DEBUG
        System.Diagnostics.Debug.Assert(cancellationToken.CanBeCanceled,
            "callerOwnsTimeout path requires a timeout-bearing token");
#endif

        try
        {
            await writeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            RememberAbandonedRequest(correlationId);
            bool isShutdown = shutdownToken.IsCancellationRequested;
            if (payloadIsBorrowed)
            {
                await AbortAndObserveFrameWriteAsync(
                    writeTask,
                    isShutdown ? DisconnectReason.ClientClose : DisconnectReason.Timeout).ConfigureAwait(false);
            }
            else
            {
                AbandonFrameWrite(writeTask, correlationId);
            }

            if (isShutdown)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw CreateFlushTimeoutException(correlationId);
        }
    }

    private async ValueTask AwaitFrameWriteCoreAsync(
        Task writeTask,
        int correlationId,
        bool payloadIsBorrowed,
        CancellationToken cancellationToken)
    {
        try
        {
            await writeTask.WaitAsync(_options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            RememberAbandonedRequest(correlationId);
            if (payloadIsBorrowed)
            {
                await AbortAndObserveFrameWriteAsync(writeTask, DisconnectReason.ClientClose).ConfigureAwait(false);
            }
            else
            {
                AbandonFrameWrite(writeTask, correlationId);
            }

            throw new OperationCanceledException(cancellationToken);
        }
        catch (TimeoutException)
        {
            RememberAbandonedRequest(correlationId);
            if (payloadIsBorrowed)
            {
                await AbortAndObserveFrameWriteAsync(writeTask, DisconnectReason.Timeout).ConfigureAwait(false);
            }
            else
            {
                AbandonFrameWrite(writeTask, correlationId);
            }

            throw CreateFlushTimeoutException(correlationId);
        }
    }

    /// <summary>
    /// The caller gave up on a frame whose write already holds the write lock, so the frame
    /// still reaches the broker unless the connection aborts. Remember its correlation id
    /// before the send path stops tracking the request, so the broker's late response is
    /// logged as a late response, not as an unknown correlation id. A request whose write
    /// never started (lock wait cancelled, serialization failed) gets no response and is not
    /// recorded.
    /// </summary>
    private void RememberAbandonedRequest(int correlationId)
    {
        _cancelledCorrelationIds.TryAdd(correlationId);
    }

    private KafkaException CreateFlushTimeoutException(int correlationId)
    {
        LogFlushTimeout(_options.RequestTimeout.TotalMilliseconds, correlationId, BrokerId);
        return new KafkaException(
            ErrorCode.RequestTimedOut,
            $"Flush timeout after {(int)_options.RequestTimeout.TotalMilliseconds}ms on connection to broker {BrokerId}");
    }

    /// <summary>
    /// Borrowed producer buffers cannot outlive their caller. Abort a stalled socket write and
    /// observe its completion before the caller can release or recycle the batch resources.
    /// </summary>
    private async Task AbortAndObserveFrameWriteAsync(Task writeTask, DisconnectReason reason)
    {
        if (!writeTask.IsCompleted)
        {
            AbortConnection(reason);
        }

        try
        {
            await writeTask.ConfigureAwait(false);
        }
        catch
        {
            // The timeout/cancellation remains the caller-visible failure.
        }
    }

    private void AbandonFrameWrite(Task writeTask, int correlationId)
    {
        _ = ObserveAbandonedFrameWriteAsync(writeTask, correlationId);
    }

    private async Task ObserveAbandonedFrameWriteAsync(Task writeTask, int correlationId)
    {
        try
        {
            await _waitForAbandonedWriteAsync(writeTask, _options.RequestTimeout).ConfigureAwait(false);

            // Completed after the caller gave up: the frame is intact, the outgoing stream is
            // still frame-aligned, and the connection remains usable. The awaiting caller
            // recorded the correlation id (RememberAbandonedRequest), so DispatchResponse
            // drops any late response as a late response to a cancelled request.
            LogAbandonedWriteCompleted(correlationId, BrokerId);
        }
        catch (TimeoutException)
        {
            // Stuck for a full further request timeout: the broker is not draining the socket.
            // Abort the connection; disposing the socket unblocks the pending write, which then
            // faults and is observed below.
            LogAbandonedWriteStuck(_options.RequestTimeout.TotalMilliseconds, correlationId, BrokerId);
            AbortConnection(DisconnectReason.Timeout);
            try
            {
                await writeTask.ConfigureAwait(false);
            }
            catch
            {
                // Exception observed; the connection is already aborted.
            }
        }
        catch
        {
            // The write faulted after the caller abandoned it; WriteFrameHoldingLockAsync
            // already aborted the connection. Nothing to do beyond observing the exception.
        }
    }

    private static Task WaitForAbandonedWriteAsync(Task writeTask, TimeSpan timeout)
    {
        return writeTask.WaitAsync(timeout);
    }

    /// <summary>
    /// Marks the connection unusable after a frame write faulted or stayed stuck past its grace
    /// period. A faulted <see cref="Stream"/> write
    /// can have transmitted part of the frame, so the outgoing stream is no longer frame-aligned:
    /// any further request written to it is misparsed by the broker (surfacing as broker-side
    /// InvalidRequestException on PRODUCE, after which the broker closes the socket while the
    /// producer keeps retrying into 30s timeouts). Marking the connection disposed makes the
    /// ConnectionPool replace it. Starting full disposal releases the pipe/stream owners and
    /// unblocks the receive loop so in-flight requests fail promptly instead of each waiting
    /// out its request timeout.
    /// </summary>
    private void AbortConnection(DisconnectReason reason)
    {
        Task disposeTask = EnsureDisposeStarted(reason);
        _ = ObserveWriteAbortDisposeAsync(disposeTask);
    }

    private async Task ObserveWriteAbortDisposeAsync(Task disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogWriteAbortDisposeFailed(ex, BrokerId);
        }
    }

    [RuntimeAsyncMethodGeneration(false)]
    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        // Capture the reader so a concurrent reconnect can never swap it mid-loop.
        ResponseFrameReader? frameReader = _frameReader;
        if (frameReader is null)
        {
            return;
        }

        if (_responseMemoryAdmissionsEnabled)
        {
            await ReceiveBoundedLoopAsync(frameReader, cancellationToken).ConfigureAwait(false);
            return;
        }

        LogReceiveLoopStarted(_host, _port);

        // Set when the receive timeout ends the loop. CreateReceiveTimeoutException logs that
        // failure itself, so the catch below must not log it a second time.
        bool receiveTimedOut = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ResponseFrame frame;
                try
                {
                    frame = await frameReader.ReadFrameAsync().ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    // Disposal aborted the read source underneath the in-flight read
                    // (reads are not cancellable; Abort is the wake-up mechanism).
                    // The post-loop block fails pending requests as "Connection closing".
                    break;
                }
                catch (Exception) when (ConsumeReceiveTimeoutExpired())
                {
                    receiveTimedOut = true;

                    // OnReceiveTimeout aborted the source: no bytes arrived within
                    // RequestTimeout while requests were pending. Without this, the
                    // connection stays in the pool appearing healthy and every
                    // subsequent request on it also times out (#670).
                    throw CreateReceiveTimeoutException();
                }

                // The remote peer closed the connection (EOF). Fail any pending requests
                // immediately so callers don't hang waiting for responses that will
                // never arrive. Without this, pending requests rely on their individual
                // RequestTimeout (30s default), which delays error detection and can
                // cause indefinite hangs when combined with BrokerSender retry cycles.
                if (frame.IsEndOfStream)
                {
                    LogReceiveLoopCompleted(_host, _port);
                    MarkDisposed(DisconnectReason.PeerClosed); // Prevent new requests from being queued on a dead connection
                    FailAllPendingRequests(CreateConnectionClosedException());
                    break;
                }

                DispatchResponse(frame.CorrelationId, frame.Buffer, reservation: null, frame.IsBufferedView);
            }

            // While loop exited normally (no exception thrown, so no catch block runs).
            // Two cases: cancellation between iterations, or EOF break (already handled above).
            if (cancellationToken.IsCancellationRequested)
            {
                MarkDisposed(DisconnectReason.ClientClose);
                FailAllPendingRequests(new OperationCanceledException("Connection closing", cancellationToken));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during shutdown — fail any pending requests so callers don't hang
            MarkDisposed(DisconnectReason.ClientClose);
            FailAllPendingRequests(new OperationCanceledException("Connection closing", cancellationToken));
        }
        catch (Exception ex)
        {
            if (receiveTimedOut)
            {
                // CreateReceiveTimeoutException already logged this failure.
            }
            else if (!_hasReceivedResponse)
            {
                LogReceiveLoopEndedBeforeFirstResponse(ex, _host, _port);
            }
            else
            {
                LogReceiveLoopError(ex);
            }

            MarkDisposed(DisconnectReason.IoError); // Prevent new requests from being queued on a dead connection
            FailAllPendingRequests(ex);
        }
        finally
        {
            DisarmReceiveTimeout();

            // The loop is the only reader; once it exits nothing else touches the reader's
            // buffers, so they can be returned eagerly (DisposeAsync's call is then a no-op).
            frameReader.Dispose();
        }
    }

    // Intentionally separate from ReceiveLoopAsync: the producer receive loop must not pay
    // a per-frame admission branch, larger frame carrier, or reservation handoff.
    [RuntimeAsyncMethodGeneration(false)]
    private async Task ReceiveBoundedLoopAsync(
        ResponseFrameReader frameReader,
        CancellationToken cancellationToken)
    {
        LogReceiveLoopStarted(_host, _port);

        // Set when the receive timeout ends the loop. CreateReceiveTimeoutException logs that
        // failure itself, so the catch below must not log it a second time.
        bool receiveTimedOut = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                BoundedResponseFrame frame;
                try
                {
                    frame = await frameReader
                        .ReadBoundedFrameAsync(_responseFrameAdmission)
                        .ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception) when (ConsumeReceiveTimeoutExpired())
                {
                    receiveTimedOut = true;
                    throw CreateReceiveTimeoutException();
                }

                if (frame.IsEndOfStream)
                {
                    LogReceiveLoopCompleted(_host, _port);
                    MarkDisposed(DisconnectReason.PeerClosed);
                    FailAllPendingRequests(CreateConnectionClosedException());
                    break;
                }

                if (frame.IsDiscarded)
                {
                    DispatchDiscardedResponse(frame.CorrelationId);
                    continue;
                }

                DispatchResponse(frame.CorrelationId, frame.Buffer, frame.Reservation, isBufferedView: false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                MarkDisposed(DisconnectReason.ClientClose);
                FailAllPendingRequests(new OperationCanceledException("Connection closing", cancellationToken));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            MarkDisposed(DisconnectReason.ClientClose);
            FailAllPendingRequests(new OperationCanceledException("Connection closing", cancellationToken));
        }
        catch (Exception ex)
        {
            if (receiveTimedOut)
            {
                // CreateReceiveTimeoutException already logged this failure.
            }
            else if (!_hasReceivedResponse)
            {
                LogReceiveLoopEndedBeforeFirstResponse(ex, _host, _port);
            }
            else
            {
                LogReceiveLoopError(ex);
            }

            MarkDisposed(DisconnectReason.IoError);
            FailAllPendingRequests(ex);
        }
        finally
        {
            DisarmReceiveTimeout();
            frameReader.Dispose();
        }
    }

    /// <summary>
    /// Invoked by <see cref="ResponseFrameReader"/> after every successful source read.
    /// Extends the receive-timeout deadline on byte progress (a large frame arriving
    /// slowly must not trip the timeout while the broker is still sending). This is the
    /// hot path — a single volatile store, no lock and no <see cref="Timer.Change(TimeSpan, TimeSpan)"/>;
    /// <see cref="OnReceiveTimeout"/> re-arms itself for the remainder when it fires
    /// before the extended deadline.
    /// </summary>
    private void OnReceiveLoopBytesRead(int bytesRead)
    {
        LogReceivedBytes(bytesRead, _host, _port);

        if (Volatile.Read(ref _receiveTimeoutDeadlineTimestamp) != 0)
        {
            Volatile.Write(ref _receiveTimeoutDeadlineTimestamp, GetReceiveTimeoutDeadlineTimestamp());
        }
    }

    private KafkaException CreateReceiveTimeoutException()
    {
        LogReceiveTimeout(_options.RequestTimeout.TotalMilliseconds, BrokerId);
        MarkDisposed(DisconnectReason.Timeout);

        return new KafkaException(
            ErrorCode.RequestTimedOut,
            $"Receive timeout after {(int)_options.RequestTimeout.TotalMilliseconds}ms - connection to broker {BrokerId} failed");
    }

    // A peer that closes the connection is a transport failure, not a protocol answer: the
    // request may or may not have been processed, and the same request on a new connection
    // (or another broker) can succeed. Without an error code the exception was not retriable,
    // so a control-plane request in flight when a broker went away failed on its first attempt.
    private static KafkaException CreateConnectionClosedException()
    {
        return new(ErrorCode.NetworkException, "Connection closed by remote peer (EOF)", isRetriable: true);
    }

    /// <param name="isBufferedView">True when <paramref name="responseData"/> is a view over the
    /// frame reader's receive buffer, valid only until the next frame is read. The view is parsed
    /// in place when the pending request's continuation will consume it synchronously inside
    /// <see cref="PooledPendingRequest.TryComplete(short, PooledResponseBuffer, IResponseMemoryReservation?)"/>;
    /// otherwise it is copied into pooled storage first. Unknown and cancelled responses are
    /// dropped without a copy.</param>
    private void DispatchResponse(
        int correlationId,
        PooledResponseBuffer responseData,
        IResponseMemoryReservation? reservation,
        bool isBufferedView)
    {
        LogReceivedResponse(correlationId, responseData.Length);

        if (TryTakeAdmittedResponseRequest(correlationId, out PendingRequestEntry pending)
            || TryGetPendingRequest(correlationId, out pending))
        {
            _hasReceivedResponse = true;
            if (isBufferedView && !pending.Request.CanParseResponseInPlace(pending.Version))
            {
                responseData = _responseBufferPool.CopyToPooledBuffer(responseData.Data.Span);
            }

            if (!pending.Request.TryComplete(pending.Version, responseData, reservation))
            {
                responseData.Dispose();
                reservation?.Dispose();
            }
        }
        else if (_cancelledCorrelationIds.TryRemove(correlationId))
        {
            _hasReceivedResponse = true;
            LogLateResponseForCancelledRequest(correlationId);
            responseData.Dispose();
            reservation?.Dispose();
        }
        else
        {
            LogUnknownCorrelationId(correlationId);
            responseData.Dispose();
            reservation?.Dispose();
        }
    }

    private ResponseFrameAdmission GetResponseFrameAdmission(int correlationId)
    {
        if (!TryGetPendingRequest(correlationId, out PendingRequestEntry pending)
            || !pending.Request.TryGetResponseMemoryPool(pending.Version, out IResponseMemoryPool? memoryPool))
        {
            return ResponseFrameAdmission.Discarded;
        }

        if (memoryPool is null)
        {
            // A send-failure cleanup removes its request without completing it, so the request
            // state can still read pending after Reset has cleared the pool. The removal released
            // the key first, so a null pool read from a returned request fails this check.
            if (!pending.Request.IsPendingAs(correlationId))
            {
                return ResponseFrameAdmission.Discarded;
            }
        }
        else
        {
            // Publish the admission before re-checking the request. A cancellation that
            // removes it either fails this check or, after its own full-fence removal, sees the
            // flag and leaves the reauthentication drain to the end of this admission.
            _admissionRequest = pending;
            Interlocked.Exchange(ref _responseAdmissionInProgress, 1);
            if (!pending.Request.IsPendingAs(correlationId))
            {
                _admissionRequest = default;
                Volatile.Write(ref _responseAdmissionInProgress, 0);
                TrySignalReauthenticationResponsesDrained();
                return ResponseFrameAdmission.Discarded;
            }
        }

        _admittedResponseRequest = pending;
        _admittedResponseCorrelationId = correlationId;
        return memoryPool is null
            ? ResponseFrameAdmission.Unrestricted
            : new ResponseFrameAdmission(memoryPool, Discard: false);
    }

    /// <summary>
    /// Takes the request <see cref="GetResponseFrameAdmission"/> found for this frame when it is
    /// still registered under <paramref name="correlationId"/>. Receive loop only.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryTakeAdmittedResponseRequest(int correlationId, out PendingRequestEntry entry)
    {
        entry = _admittedResponseRequest;
        if (entry.Request is null)
        {
            return false;
        }

        _admittedResponseRequest = default;
        return _admittedResponseCorrelationId == correlationId && entry.Request.IsPendingAs(correlationId);
    }

    /// <summary>
    /// Invoked by <see cref="ResponseFrameReader"/> when admission waits and when admission
    /// ends (including synchronous reservations). The wait is local backpressure while the
    /// application drains buffered records, not broker silence: it must neither expire the
    /// connection receive timeout nor fail the admitted request with its request timeout.
    /// </summary>
    private void OnResponseAdmissionWait(bool waiting)
    {
        PendingRequestEntry request = _admissionRequest;
        if (waiting)
        {
            request.Request?.TryBeginAdmissionWait(request.Version);
            Volatile.Write(ref _responseAdmissionWaiting, 1);
            return;
        }

        if (IsResponseAdmissionWaiting)
        {
            // Restamp before clearing the flag: a timer that observes the cleared flag also
            // observes a deadline that starts from admission, not from the last byte read.
            if (Volatile.Read(ref _receiveTimeoutDeadlineTimestamp) != 0)
            {
                Volatile.Write(ref _receiveTimeoutDeadlineTimestamp, GetReceiveTimeoutDeadlineTimestamp());
            }

            Volatile.Write(ref _responseAdmissionWaiting, 0);
            request.Request?.EndAdmissionWait(request.Version);
        }

        _admissionRequest = default;
        Volatile.Write(ref _responseAdmissionInProgress, 0);
        TrySignalReauthenticationResponsesDrained();
    }

    private void DispatchDiscardedResponse(int correlationId)
    {
        if (_cancelledCorrelationIds.TryRemove(correlationId))
        {
            _hasReceivedResponse = true;
            LogLateResponseForCancelledRequest(correlationId);
            return;
        }

        LogUnknownCorrelationId(correlationId);
    }

    /// <summary>
    /// Reserves one of the connection's <see cref="_maxPendingRequests"/> pending-request
    /// slots. The uncontended path is one CAS on <see cref="_pendingRequestCount"/>; only a
    /// full connection, or one with waiters queued ahead, waits on
    /// <see cref="_pendingRequestSlotWaiters"/>.
    /// </summary>
    private ValueTask ReservePendingRequestSlotAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConnection));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _pendingRequestSlotWaiterCount) != 0 || !TryReservePendingRequestSlot())
        {
            return ReservePendingRequestSlotSlowAsync(cancellationToken);
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            ReleasePendingRequestSlot();
            throw new ObjectDisposedException(nameof(KafkaConnection));
        }

        return default;
    }

    private bool TryReservePendingRequestSlot()
    {
        int count = Volatile.Read(ref _pendingRequestCount);
        while (count < _maxPendingRequests)
        {
            // Stamp before the count makes the request visible: a timeout callback that sees
            // the new count also sees a deadline measured from this send (see OnReceiveTimeout).
            StampReceiveTimeoutDeadline();
            int observed = Interlocked.CompareExchange(ref _pendingRequestCount, count + 1, count);
            if (observed == count)
            {
                ArmReceiveTimeoutIfDormant();
                return true;
            }

            count = observed;
        }

        return false;
    }

    private async ValueTask ReservePendingRequestSlotSlowAsync(CancellationToken cancellationToken)
    {
        // Registering first pairs with ReleasePendingRequestSlot: a release either sees this
        // waiter and signals, or this waiter's next attempt sees the released slot.
        Interlocked.Increment(ref _pendingRequestSlotWaiterCount);
        CancellationTokenSource? linkedCts = null;
        bool holdsWakeup = false;
        try
        {
            while (true)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(KafkaConnection));
                }

                // A cancelled caller must not take a slot that opened after its last check.
                cancellationToken.ThrowIfCancellationRequested();
                if (TryReservePendingRequestSlot())
                {
                    holdsWakeup = false;
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        return;
                    }

                    ReleasePendingRequestSlot();
                    throw new ObjectDisposedException(nameof(KafkaConnection));
                }

                linkedCts ??= CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _pendingRequestSlotCts.Token);
                holdsWakeup = false;
                await _pendingRequestSlotWaiters.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                holdsWakeup = true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConnection));
        }
        finally
        {
            linkedCts?.Dispose();
            int remainingWaiters = Interlocked.Decrement(ref _pendingRequestSlotWaiterCount);
            if (holdsWakeup)
            {
                // This waiter consumed a release's wake-up without taking the slot. Pass the
                // wake-up on, or a remaining waiter could sleep beside a free slot.
                SignalPendingRequestSlotWaiter(remainingWaiters);
            }
        }
    }

    /// <summary>
    /// Releases a reservation taken by <see cref="ReservePendingRequestSlotAsync"/>, after its
    /// request (if any) has left the pending-request table.
    /// </summary>
    private void ReleasePendingRequestSlot()
    {
        int remaining = Interlocked.Decrement(ref _pendingRequestCount);
        Debug.Assert(remaining >= 0);

        if (remaining == 0)
        {
            TrySignalReauthenticationResponsesDrained();
            if (Volatile.Read(ref _disposed) != 0)
            {
                Volatile.Read(ref _pendingRequestsDrained)?.TrySetResult();
            }
        }

        // No timer work on the response path: the armed timer evaluates the stamped deadline
        // when it fires and goes dormant if nothing is pending.
        // Signal only while queued wake-ups are fewer than registered waiters. Each queued
        // wake-up is consumed after this decrement and its consumer retries, so a waiter that
        // already has one still sees the released slot, and a burst of releases cannot leave
        // wake-ups behind that later full-connection reservations would spin through.
        SignalPendingRequestSlotWaiter(Volatile.Read(ref _pendingRequestSlotWaiterCount));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SignalPendingRequestSlotWaiter(int waiters)
    {
        if (waiters != 0 && _pendingRequestSlotWaiters.CurrentCount < waiters)
        {
            _pendingRequestSlotWaiters.Release();
        }
    }

    private void MarkDisposed(DisconnectReason reason)
    {
        Interlocked.CompareExchange(ref _disconnectReason, (int)reason, (int)DisconnectReason.None);
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Volatile.Write(
                ref _lastConnectionStateChangeTimestampMs,
                Dekaf.MonotonicClock.GetMilliseconds());
        }

        if (Volatile.Read(ref _connected) != 0)
        {
            RecordDisconnectOnce();
        }

        _reauthenticationGate?.Close();
        DisarmReceiveTimeout();
        CancelPendingRequestSlotWaiters();
    }

    private void CancelPendingRequestSlotWaiters()
    {
        try
        {
            _pendingRequestSlotCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Registers a request under a reserved slot and returns its correlation ID. An ID whose
    /// slot an older request still holds is skipped; the reservation guarantees a free slot.
    /// </summary>
    private int AddPendingRequest(PooledPendingRequest request)
    {
        while (true)
        {
            int correlationId = NextCorrelationId();
            if (TryAddPendingRequest(correlationId, request))
            {
                return correlationId;
            }
        }
    }

    private bool TryAddPendingRequest(int correlationId, PooledPendingRequest request)
    {
        // The key is written before the slot publishes the request, so a reader that finds the
        // request through the slot sees the key for this registration.
        request.SetPendingKey(correlationId);
        if (Interlocked.CompareExchange(ref GetPendingRequestSlot(correlationId), request, null) is null)
        {
            return true;
        }

        request.ClearPendingKey();
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetPendingRequest(int correlationId, out PendingRequestEntry entry)
    {
        PooledPendingRequest? request = Volatile.Read(ref GetPendingRequestSlot(correlationId));
        if (request is not null && request.TryGetPendingVersion(correlationId, out short version))
        {
            entry = new PendingRequestEntry(request, version);
            return true;
        }

        entry = default;
        return false;
    }

    private bool TryRemovePendingRequest(int correlationId, out PendingRequestEntry entry)
    {
        PooledPendingRequest? request = Volatile.Read(ref GetPendingRequestSlot(correlationId));
        if (request is not null && request.TryReleasePendingKey(correlationId, out short version))
        {
            OnPendingRequestRemoved(correlationId);
            entry = new PendingRequestEntry(request, version);
            return true;
        }

        entry = default;
        return false;
    }

    /// <summary>
    /// Removes <paramref name="request"/> if it is still registered under
    /// <paramref name="correlationId"/>. Exactly one caller wins; the winner returns the request
    /// to its pool. A request that was removed and reused carries another correlation ID, so a
    /// late caller cannot remove its new registration.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryRemovePendingRequest(PooledPendingRequest request, int correlationId)
    {
        if (!request.TryReleasePendingKey(correlationId, out _))
        {
            return false;
        }

        OnPendingRequestRemoved(correlationId);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnPendingRequestRemoved(int correlationId)
    {
        // Only the winner of the key release writes the slot, and no request can claim it
        // until this write, so the slot still holds the removed request here.
        Volatile.Write(ref GetPendingRequestSlot(correlationId), null);
        ReleasePendingRequestSlot();
    }

    private int GetPendingRequestCount()
    {
        return Volatile.Read(ref _pendingRequestCount);
    }

    private Task WaitForPendingRequestsDrainedAsync()
    {
        if (GetPendingRequestCount() == 0)
        {
            return Task.CompletedTask;
        }

        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _pendingRequestsDrained, drained);

        // Close the race where the final owner removed its request before the
        // completion source was published.
        if (GetPendingRequestCount() == 0)
        {
            drained.TrySetResult();
        }

        return drained.Task;
    }

    private async Task DrainResponsesBeforeReauthenticationAsync(CancellationToken cancellationToken)
    {
        // Request admission is paused, but pipelined sends leave the SASL gate after writing.
        // Drain their responses before putting a handshake behind a locally blocked fetch.
        if (!HasPendingRequests() && Volatile.Read(ref _responseAdmissionInProgress) == 0)
        {
            return;
        }

        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _reauthenticationResponsesDrained, drained);
        try
        {
            TrySignalReauthenticationResponsesDrained();
            await drained.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _reauthenticationResponsesDrained, null);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TrySignalReauthenticationResponsesDrained()
    {
        TaskCompletionSource? drained = Volatile.Read(ref _reauthenticationResponsesDrained);
        if (drained is not null)
        {
            TryCompleteReauthenticationResponsesDrained(drained);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryCompleteReauthenticationResponsesDrained(TaskCompletionSource drained)
    {
        // Caller cancellation can remove the last request after its pool is selected,
        // before the wait callback runs. Only the receive loop can finish admission.
        if (!HasPendingRequests() && Volatile.Read(ref _responseAdmissionInProgress) == 0)
        {
            drained.TrySetResult();
        }
    }

    private bool HasPendingRequests()
    {
        return Volatile.Read(ref _pendingRequestCount) != 0;
    }

    private bool TryAcquireLease()
    {
        if (Volatile.Read(ref _retirementState) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        Interlocked.Increment(ref _leaseCount);
        if (Volatile.Read(ref _retirementState) == 0 && Volatile.Read(ref _disposed) == 0)
        {
            return true;
        }

        ReleaseLease();
        return false;
    }

    private void ReleaseLease()
    {
        int remaining = Interlocked.Decrement(ref _leaseCount);
        Debug.Assert(remaining >= 0);
    }

    private TrackedOperation TrackOperation()
    {
        Interlocked.Increment(ref _activeOperationCount);
        if (Volatile.Read(ref _retirementState) < 2 && Volatile.Read(ref _disposed) == 0)
        {
            return new TrackedOperation(this);
        }

        EndTrackedOperation();
        throw new ObjectDisposedException(nameof(KafkaConnection), "Connection has been retired");
    }

    private void EndTrackedOperation()
    {
        int remaining = Interlocked.Decrement(ref _activeOperationCount);
        Debug.Assert(remaining >= 0);
    }

    private readonly struct TrackedOperation(KafkaConnection connection) : IDisposable
    {
        public void Dispose()
        {
            connection.EndTrackedOperation();
        }
    }

    /// <summary>
    /// Extends the receive-timeout deadline for a request about to become pending. The
    /// deadline is a plain stamp — the timer is only armed when it was dormant (see
    /// <see cref="ArmReceiveTimeoutIfDormant"/>), so steady traffic costs one volatile write
    /// per request instead of a lock plus <see cref="Timer.Change(TimeSpan, TimeSpan)"/> on
    /// every send and response (worst-case TimerQueue churn at in-flight depth ≤ 1). When the
    /// timer fires early it re-arms for the stamped remainder (see
    /// <see cref="OnReceiveTimeout"/>), so the deadline stays authoritative.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StampReceiveTimeoutDeadline()
    {
        if (Volatile.Read(ref _receiveTimeoutExpired) != 0)
        {
            Volatile.Write(ref _receiveTimeoutExpired, 0);
        }

        Volatile.Write(ref _receiveTimeoutDeadlineTimestamp, GetReceiveTimeoutDeadlineTimestamp());
    }

    /// <summary>
    /// Arms the receive-timeout timer if it is dormant. Call only after the full-fence
    /// increment of <see cref="_pendingRequestCount"/> that follows
    /// <see cref="StampReceiveTimeoutDeadline"/>: that RMW orders the deadline store and the
    /// count before the armed load below, pairing with the dormant handoff in
    /// <see cref="OnReceiveTimeout"/>. Either this load sees the timer dormant and arms it, or
    /// the callback's exchange preceded it and the callback's re-check sees the pending request
    /// and its deadline. Do not move this before the increment: without that RMW the deadline
    /// store and the armed load may reorder, and a callback reclaiming the armed slot could
    /// evaluate a stale past deadline with a request pending and spuriously expire the
    /// connection.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ArmReceiveTimeoutIfDormant()
    {
        if (Volatile.Read(ref _receiveTimeoutArmed) == 0
            && Interlocked.CompareExchange(ref _receiveTimeoutArmed, 1, 0) == 0)
        {
            ArmReceiveTimeoutTimer(_options.RequestTimeout);
        }
    }

    private void ArmReceiveTimeoutTimer(TimeSpan dueTime)
    {
        lock (_receiveTimeoutGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                GetOrCreateReceiveTimeoutTimer().Change(dueTime, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
            }
        }
    }

    private void DisarmReceiveTimeout()
    {
        Volatile.Write(ref _receiveTimeoutExpired, 0);
        Volatile.Write(ref _receiveTimeoutDeadlineTimestamp, 0);
        Timer? timer = Volatile.Read(ref _receiveTimeoutTimer);
        if (timer is null)
        {
            return;
        }

        try
        {
            timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
    }

    private Timer GetOrCreateReceiveTimeoutTimer()
    {
        Timer? existing = Volatile.Read(ref _receiveTimeoutTimer);
        if (existing is not null)
        {
            return existing;
        }

        var created = new Timer(static state => ((KafkaConnection)state!).OnReceiveTimeout(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        existing = Interlocked.CompareExchange(ref _receiveTimeoutTimer, created, null);
        if (existing is null)
        {
            return created;
        }

        created.Dispose();
        return existing;
    }

    private void OnReceiveTimeout()
    {
        while (true)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // Count before deadline: a send stamps its deadline before its count increment, so a
            // pending request seen here comes with a deadline no older than its send.
            bool hasPendingRequests = HasPendingRequests();
            long deadlineTimestamp = Volatile.Read(ref _receiveTimeoutDeadlineTimestamp);
            if (hasPendingRequests && deadlineTimestamp != 0)
            {
                long now = Stopwatch.GetTimestamp();
                // This timer also owns per-request timeouts (ArmDeadline): it wakes at the
                // earlier of the receive deadline and the earliest request deadline. A request
                // deadline stamped after this scan is at least now + RequestTimeout, which is
                // never earlier than the receive deadline this callback re-arms for.
                long remainingTimestamp = deadlineTimestamp - now;
                long requestRemainingTimestamp = ExpireRequestDeadlines(now) - now;
                if (remainingTimestamp > 0)
                {
                    // New sends and byte progress only stamp the deadline forward
                    // (StampReceiveTimeoutDeadline / OnReceiveLoopBytesRead) — sleep out
                    // the remainder; the timer stays armed.
                    RearmReceiveTimeoutForRemainder(Math.Min(remainingTimestamp, requestRemainingTimestamp));
                    return;
                }

                if (Volatile.Read(ref _responseAdmissionWaiting) != 0)
                {
                    // The receive loop holds a broker response while it waits for
                    // fetch-buffer memory. Check again after a full timeout; the end of the
                    // wait restamps the deadline (OnResponseAdmissionWait).
                    if (requestRemainingTimestamp < _receiveTimeoutStopwatchTicks)
                    {
                        RearmReceiveTimeoutForRemainder(requestRemainingTimestamp);
                    }
                    else
                    {
                        ArmReceiveTimeoutTimer(_options.RequestTimeout);
                    }

                    return;
                }

                // The wait can end between the deadline read and the flag read. Its restamp
                // is published before the flag clears, so a changed deadline means fresh
                // progress: evaluate it again instead of expiring on the stale value.
                if (Volatile.Read(ref _receiveTimeoutDeadlineTimestamp) != deadlineTimestamp)
                {
                    continue;
                }

                Volatile.Write(ref _receiveTimeoutExpired, 1);

                // Reads are not cancellable — aborting the source is how the timer interrupts an
                // in-flight read (see ResponseFrameReader.Abort). The receive loop observes the
                // faulted read together with the expired flag and tears the connection down.
                // The pending-request check above keeps a drained connection alive; the remaining
                // race window (last request completing between that check and the abort) at worst
                // tears down a connection the pool would replace anyway.
                _frameReader?.Abort();
                return;
            }

            // Nothing pending: go dormant instead of rescheduling. The full-fence
            // exchange pairs with a send's count increment and ArmReceiveTimeoutIfDormant —
            // either that send sees the timer dormant and re-arms it after this release, or
            // the re-check below observes its count and stamped deadline and this callback
            // reclaims the armed slot and loops to evaluate it.
            Interlocked.Exchange(ref _receiveTimeoutArmed, 0);
            if (!HasPendingRequests() || Volatile.Read(ref _receiveTimeoutDeadlineTimestamp) == 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _receiveTimeoutArmed, 1, 0) != 0)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Expires every pending request whose connection-owned deadline (see
    /// <see cref="PooledPendingRequest.ArmDeadline"/>) has passed and returns the earliest
    /// deadline still armed, or <see cref="long.MaxValue"/> when none is. Runs on the timeout
    /// timer, about once per request timeout under steady traffic, so the scan of the
    /// in-flight set is amortized over every request sent in that window.
    /// </summary>
    private long ExpireRequestDeadlines(long now)
    {
        long earliestDeadline = long.MaxValue;
        PooledPendingRequest?[] table = _pendingRequestTable;
        for (int i = 0; i < table.Length; i++)
        {
            PooledPendingRequest? request = Volatile.Read(ref table[i]);
            if (request is null)
            {
                continue;
            }

            long key = request.PendingKey;
            if (!PooledPendingRequest.IsRegisteredKey(key))
            {
                continue;
            }

            long deadline = request.DeadlineTimestamp;
            if (deadline == 0)
            {
                continue;
            }

            if (deadline - now > 0)
            {
                earliestDeadline = Math.Min(earliestDeadline, deadline);
                continue;
            }

            // The deadline belongs to the registration read above only if the request is still
            // registered after reading it: a reused request re-arms after a new registration.
            // Consuming it by value then leaves a later registration's deadline alone.
            if (request.PendingKey != key || !request.TryConsumeDeadline(deadline))
            {
                continue;
            }

            // No lock is held, so an inline continuation may remove its entry from here.
            request.OnDeadlineExpired(PooledPendingRequest.GetPendingKeyVersion(key));
        }

        return earliestDeadline;
    }

    /// <summary>
    /// The deadline for a request whose timeout the connection owns, or 0 when
    /// <see cref="ConnectionOptions.RequestTimeout"/> is infinite.
    /// </summary>
    private long GetRequestDeadlineTimestamp()
    {
        return _options.RequestTimeout == Timeout.InfiniteTimeSpan ? 0 : GetReceiveTimeoutDeadlineTimestamp();
    }

    private void RearmReceiveTimeoutForRemainder(long remainingTimestamp)
    {
        // Teardown belt: DisarmReceiveTimeout is the only writer of 0 and runs only
        // after _disposed is set, so a zero deadline means mid-teardown, never idle.
        // The gate never ordered this lock-free field; the _disposed check inside
        // ArmReceiveTimeoutTimer is the real protection.
        if (Volatile.Read(ref _receiveTimeoutDeadlineTimestamp) == 0)
        {
            return;
        }

        ArmReceiveTimeoutTimer(TimeSpan.FromSeconds(remainingTimestamp / (double)Stopwatch.Frequency));
    }

    private bool ConsumeReceiveTimeoutExpired()
    {
        return Interlocked.Exchange(ref _receiveTimeoutExpired, 0) != 0;
    }

    private long GetReceiveTimeoutDeadlineTimestamp()
    {
        return Stopwatch.GetTimestamp() + _receiveTimeoutStopwatchTicks;
    }

    private void Touch()
    {
        Touch(Dekaf.MonotonicClock.GetMilliseconds());
    }

    private void Touch(long timestampMs)
    {
        Volatile.Write(ref _lastUsedTimestampMs, timestampMs);
    }

    private void TouchSuccessful()
    {
        long timestampMs = Dekaf.MonotonicClock.GetMilliseconds();
        Volatile.Write(ref _lastUsedTimestampMs, timestampMs);
        Volatile.Write(ref _lastSuccessfulRequestTimestampMs, timestampMs);
    }

    /// <summary>
    /// After adding a pending request, double-check that the connection hasn't been disposed.
    /// Closes the race where FailAllPendingRequests scans the table between our first
    /// _disposed check and the slot CAS that published the request. The CAS is a full fence,
    /// so either this read sees _disposed or the scan sees the request.
    /// </summary>
    private void ThrowIfDisposedAfterAddingPendingRequest(PooledPendingRequest request, int correlationId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            if (TryRemovePendingRequest(request, correlationId))
            {
                _pendingRequestPool.Return(request);
            }

            throw new ObjectDisposedException(nameof(KafkaConnection));
        }
    }

    private void FailAllPendingRequests(Exception ex)
    {
        // Do NOT remove from the table here. The awaiter's finally block in
        // AwaitAndParseResponseAsync (or the catch in SendAsync/SendPipelinedAsync)
        // will TryRemove and return the request to the pool.
        //
        // If we remove here, the awaiter can't find the request in the table,
        // so it never returns it to the pool — causing a pool leak that forces
        // constant allocation of new PooledPendingRequest objects.
        //
        // Pipelined completions run inline and remove their entries; the scan holds no lock,
        // so they can. TrySetException completes only the registration read here: a request
        // removed and reused meanwhile has a new version.
        PooledPendingRequest?[] table = _pendingRequestTable;
        for (int i = 0; i < table.Length; i++)
        {
            PooledPendingRequest? request = Volatile.Read(ref table[i]);
            if (request is not null && request.TryGetPendingVersion(out short version))
            {
                request.TrySetException(version, ex);
            }
        }
    }

#if NETSTANDARD2_0
    private async ValueTask AuthenticateAsClientNetStandardAsync(
        SslStream sslStream,
        string targetHost,
        CancellationToken cancellationToken)
    {
        TlsConfig? tlsConfig = _options.TlsConfig;
        X509Certificate2Collection? clientCertificates = LoadClientCertificatesWithOwnership(tlsConfig);
        System.Security.Authentication.SslProtocols enabledProtocols = tlsConfig?.EnabledSslProtocols ?? System.Security.Authentication.SslProtocols.None;
        bool checkCertificateRevocation = tlsConfig?.CheckCertificateRevocation ?? false;

        await sslStream
            .AuthenticateAsClientAsync(
                tlsConfig?.TargetHost ?? targetHost,
                clientCertificates,
                enabledProtocols,
                checkCertificateRevocation)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }
#endif

#if !NETSTANDARD2_0
    private SslClientAuthenticationOptions BuildSslClientAuthenticationOptions(string targetHost)
    {
        TlsConfig? tlsConfig = _options.TlsConfig;
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = tlsConfig?.TargetHost ?? targetHost,
            RemoteCertificateValidationCallback = BuildRemoteCertificateValidationCallback()
        };

        // Configure enabled SSL protocols if specified
        if (tlsConfig?.EnabledSslProtocols is not null)
        {
            options.EnabledSslProtocols = tlsConfig.EnabledSslProtocols.Value;
        }

        // Configure certificate revocation checking
        if (tlsConfig is not null)
        {
            options.CertificateRevocationCheckMode = tlsConfig.CheckCertificateRevocation
                ? X509RevocationMode.Online
                : X509RevocationMode.NoCheck;
        }

        // Configure client certificate for mTLS
        X509Certificate2Collection? clientCertificates = LoadClientCertificatesWithOwnership(tlsConfig);
        if (clientCertificates is { Count: > 1 })
        {
            // ClientCertificates never sends intermediates from the collection; a context does.
            // Offline: connecting must not wait for certificate downloads.
            options.ClientCertificateContext = SslStreamCertificateContext.Create(
                clientCertificates[0],
                clientCertificates,
                offline: true);
        }
        else if (clientCertificates is not null)
        {
            options.ClientCertificates = clientCertificates;
        }

        return options;
    }
#endif

    private RemoteCertificateValidationCallback? BuildRemoteCertificateValidationCallback()
    {
        TlsConfig? tlsConfig = _options.TlsConfig;
        RemoteCertificateValidationCallback? callback = _options.RemoteCertificateValidationCallback;
        bool validateServerCertificateHostName = tlsConfig?.ValidateServerCertificateHostName ?? true;

        // Configure server certificate validation
        if (tlsConfig is not null && !tlsConfig.ValidateServerCertificate)
        {
            // Disable server certificate validation (not recommended for production)
            // This is intentional when user explicitly sets ValidateServerCertificate = false
#pragma warning disable CA5359 // Do not disable certificate validation
            return (_, _, _, _) => true;
#pragma warning restore CA5359
        }

        if (callback is not null)
        {
            return callback;
        }

        if (HasCustomCaCertificate(tlsConfig))
        {
            // Custom CA certificate validation
            X509Certificate2Collection caCertificates = LoadCaCertificatesWithOwnership(tlsConfig!);
            X509RevocationMode revocationMode = tlsConfig!.CheckCertificateRevocation
                ? X509RevocationMode.Online
                : X509RevocationMode.NoCheck;
            return (_, certificate, chain, sslPolicyErrors) =>
            {
                bool isValid = ValidateServerCertificate(
                    certificate,
                    chain,
                    ApplyServerCertificateHostNamePolicy(sslPolicyErrors, validateServerCertificateHostName),
                    caCertificates,
                    revocationMode,
                    out string? failureDetail);
                _tlsCertificateValidationFailure = failureDetail;
                return isValid;
            };
        }

        if (!validateServerCertificateHostName)
        {
            return static (_, _, _, sslPolicyErrors) =>
                ApplyServerCertificateHostNamePolicy(sslPolicyErrors, validateServerCertificateHostName: false) ==
                SslPolicyErrors.None;
        }

        return null;
    }

    internal static SslPolicyErrors ApplyServerCertificateHostNamePolicy(
        SslPolicyErrors sslPolicyErrors,
        bool validateServerCertificateHostName)
    {
        return validateServerCertificateHostName
            ? sslPolicyErrors
            : sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateNameMismatch;
    }

    private void ConfigureTcpKeepAlive(Socket socket)
    {
        if (!_options.EnableTcpKeepAlive)
        {
            return;
        }

        TrySetSocketOption(socket, SocketOptionLevel.Socket, SocketOptionName.KeepAlive, 1);

#if !NETSTANDARD2_0
        int keepAliveTimeSeconds = ToPositiveSeconds(_options.TcpKeepAliveTime);
        if (keepAliveTimeSeconds > 0)
        {
            TrySetSocketOption(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, keepAliveTimeSeconds);
        }

        int keepAliveIntervalSeconds = ToPositiveSeconds(_options.TcpKeepAliveInterval);
        if (keepAliveIntervalSeconds > 0)
        {
            TrySetSocketOption(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, keepAliveIntervalSeconds);
        }

        if (_options.TcpKeepAliveRetryCount > 0)
        {
            TrySetSocketOption(socket, SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, _options.TcpKeepAliveRetryCount);
        }
#endif
    }

    private static int ToPositiveSeconds(TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
        {
            return 0;
        }

        return (int)Math.Min(Math.Ceiling(value.TotalSeconds), int.MaxValue);
    }

    private static void TrySetSocketOption(Socket socket, SocketOptionLevel level, SocketOptionName name, int value)
    {
        try
        {
            socket.SetSocketOption(level, name, value);
        }
        catch (SocketException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }
        catch (NotSupportedException)
        {
        }
    }

    private static bool HasCustomCaCertificate(TlsConfig? tlsConfig)
    {
        if (tlsConfig is null)
        {
            return false;
        }

        return tlsConfig.CaCertificatePath is not null ||
               tlsConfig.CaCertificateObject is not null ||
               tlsConfig.CaCertificateCollection is not null;
    }

    /// <summary>
    /// Loads CA certificates and tracks ownership for disposal.
    /// Certificates loaded from files are owned by this instance and will be disposed.
    /// Certificates provided directly via TlsConfig are NOT owned.
    /// </summary>
    private X509Certificate2Collection LoadCaCertificatesWithOwnership(TlsConfig tlsConfig)
    {
        if (tlsConfig.CaCertificateCollection is not null)
        {
            // Not owned - provided by caller
            return tlsConfig.CaCertificateCollection;
        }

        if (tlsConfig.CaCertificateObject is not null)
        {
            // Not owned - provided by caller
            return [tlsConfig.CaCertificateObject];
        }

        if (tlsConfig.CaCertificatePath is not null)
        {
            // Owned - loaded from file, must dispose
            X509Certificate2Collection collection = TlsCertificateLoader.LoadCaCertificates(tlsConfig.CaCertificatePath);
            _loadedCaCertificates = collection;
            return collection;
        }

        return [];
    }

    /// <summary>
    /// Loads the client certificate, followed by any intermediates from its file, and tracks ownership for disposal.
    /// Certificates loaded from files are owned by this instance and will be disposed.
    /// Certificates provided directly via TlsConfig are NOT owned.
    /// </summary>
    private X509Certificate2Collection? LoadClientCertificatesWithOwnership(TlsConfig? tlsConfig)
    {
        if (tlsConfig?.ClientCertificate is not null)
        {
            // Not owned - provided by caller
            return [tlsConfig.ClientCertificate];
        }

        if (tlsConfig?.ClientCertificatePath is not null)
        {
            // Owned - loaded from file, must dispose
            _loadedClientCertificates = TlsCertificateLoader.LoadClientCertificates(tlsConfig);
            return _loadedClientCertificates;
        }

        return null;
    }

    // id-kp-serverAuth (RFC 5280); SslStream requires it of a server certificate.
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    internal static bool ValidateServerCertificate(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors,
        X509Certificate2Collection trustedCaCertificates,
        X509RevocationMode revocationMode,
        out string? failureDetail)
    {
        failureDetail = null;
        if (certificate is null)
        {
            failureDetail = "the broker did not provide a certificate";
            return false;
        }

        // If there are no policy errors, the certificate is valid
        if (sslPolicyErrors == SslPolicyErrors.None)
        {
            return true;
        }

        // If the only error is an untrusted root, validate against our custom CA
        if (sslPolicyErrors == SslPolicyErrors.RemoteCertificateChainErrors && chain is not null)
        {
            // Track if we created a new certificate to dispose it later
            X509Certificate2? ownedCert = null;
            try
            {
                X509Certificate2 cert2 = certificate as X509Certificate2 ?? (ownedCert = new X509Certificate2(certificate));

                // Build a new chain with our custom trust store. Carry over the policy SslStream
                // applied to the handshake chain: the configured revocation mode and the
                // server-authentication EKU requirement.
                using var customChain = new X509Chain();
                customChain.ChainPolicy.RevocationMode = revocationMode;
                customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                customChain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));

                // A fresh chain cannot see the intermediates the broker sent in the handshake
                // (on Linux and macOS they are only in the handshake chain), so pass them in.
                customChain.ChainPolicy.ExtraStore.AddRange(chain.ChainPolicy.ExtraStore);
                for (int i = 1; i < chain.ChainElements.Count; i++)
                {
                    customChain.ChainPolicy.ExtraStore.Add(chain.ChainElements[i].Certificate);
                }
#if NETSTANDARD2_0
                foreach (X509Certificate2 caCert in trustedCaCertificates)
                {
                    customChain.ChainPolicy.ExtraStore.Add(caCert);
                }
#else
                customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;

                foreach (X509Certificate2 caCert in trustedCaCertificates)
                {
                    customChain.ChainPolicy.CustomTrustStore.Add(caCert);
                }
#endif

                if (customChain.Build(cert2))
                {
                    if (IsChainRootedInTrustedCa(customChain, trustedCaCertificates))
                    {
                        return true;
                    }

                    failureDetail = "the certificate chain does not terminate at a configured CA";
                }
                else
                {
                    failureDetail = string.Join(
                        "; ",
                        customChain.ChainStatus.Select(status =>
                            $"{status.Status}: {status.StatusInformation.Trim()}"));
                }
            }
            finally
            {
                ownedCert?.Dispose();
            }
        }

        failureDetail ??= sslPolicyErrors.ToString();
        return false;
    }

    private static bool IsChainRootedInTrustedCa(
        X509Chain chain,
        X509Certificate2Collection trustedCaCertificates)
    {
        foreach (X509ChainStatus status in chain.ChainStatus)
        {
            if (status.Status != X509ChainStatusFlags.UntrustedRoot &&
                status.Status != X509ChainStatusFlags.NoError)
            {
                return false;
            }
        }

        if (chain.ChainElements.Count == 0)
        {
            return false;
        }

        X509Certificate2 rootCert = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
        foreach (X509Certificate2 caCert in trustedCaCertificates)
        {
            if (string.Equals(rootCert.Thumbprint, caCert.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask PerformSaslAuthenticationAsync(CancellationToken cancellationToken)
    {
        if (_stream is null)
        {
            throw new InvalidOperationException("Not connected");
        }

        LogStartingSaslAuthentication(_options.SaslMechanism);

        long sessionLifetimeMs = await PerformSaslExchangeAsync(cancellationToken).ConfigureAwait(false);

        LogSaslAuthenticationSuccessful(_options.SaslMechanism);

        // Schedule re-authentication if the broker reported a session lifetime (KIP-368)
        ScheduleReauthentication(sessionLifetimeMs);
    }

    /// <summary>
    /// Performs the full SASL handshake + authenticate exchange and returns the session lifetime in milliseconds.
    /// This method is used for both initial authentication and re-authentication.
    /// </summary>
    private async ValueTask<long> PerformSaslExchangeAsync(CancellationToken cancellationToken)
    {
        // Resolve dynamic credentials once per authentication attempt, then create a fresh authenticator.
        ISaslAuthenticator authenticator = await CreateSaslAuthenticatorAsync(cancellationToken).ConfigureAwait(false);

        long sessionLifetimeMs = 0;

        try
        {
            // Step 1: Send SaslHandshake to negotiate mechanism
            SaslHandshakeResponse handshakeResponse = await SendSaslMessageAsync<SaslHandshakeRequest, SaslHandshakeResponse>(
                new SaslHandshakeRequest { Mechanism = authenticator.MechanismName },
                1, // Use v1 for SaslHandshake
                cancellationToken).ConfigureAwait(false);

            if (handshakeResponse.ErrorCode != ErrorCode.None)
            {
                throw new AuthenticationException(
                    $"SASL handshake failed: {handshakeResponse.ErrorCode}. " +
                    $"Supported mechanisms: {string.Join(", ", handshakeResponse.Mechanisms)}");
            }

            LogSaslHandshakeSuccessful();

            // Step 2: Perform authentication exchanges
            await PrepareSaslAuthenticatorAsync(authenticator, cancellationToken).ConfigureAwait(false);

            byte[] authBytes = authenticator.GetInitialResponse();

            // Always send the initial client response at least once. Single-round mechanisms
            // (PLAIN, OAUTHBEARER) mark themselves complete in GetInitialResponse, so gating
            // the send on !IsComplete would skip transmitting credentials entirely.
            do
            {
                byte[] sentAuthBytes = authBytes;
                SaslAuthenticateResponse authResponse;
                try
                {
                    authResponse = await SendSaslMessageAsync<SaslAuthenticateRequest, SaslAuthenticateResponse>(
                        new SaslAuthenticateRequest { AuthBytes = sentAuthBytes },
                        2, // Use v2 for SaslAuthenticate (flexible version)
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    SaslCredentialBuffers.Clear(sentAuthBytes);
                }

                if (authResponse.ErrorCode != ErrorCode.None)
                {
                    InvalidateRejectedOAuthBearerToken(authenticator, authResponse.ErrorCode);
                    throw new AuthenticationException(
                        authResponse.ErrorCode,
                        $"SASL authentication failed: {authResponse.ErrorCode}" +
                        (authResponse.ErrorMessage is not null ? $" - {authResponse.ErrorMessage}" : ""));
                }

                // Capture session lifetime from the last successful auth response (KIP-368)
                sessionLifetimeMs = authResponse.SessionLifetimeMs;

                if (authenticator.IsComplete)
                {
                    break;
                }

                byte[] challenge = authResponse.AuthBytes;
                byte[]? response;
                try
                {
                    response = authenticator.EvaluateChallenge(challenge);
                }
                catch (AuthenticationException)
                {
                    InvalidateRejectedOAuthBearerToken(authenticator, ErrorCode.SaslAuthenticationFailed);
                    throw;
                }

                if (response is null)
                {
                    break;
                }

                // A final client token still needs to reach the broker even if evaluating
                // the challenge marked the authenticator complete (for example GSSAPI).
                authBytes = response;
            }
            while (true);
        }
        finally
        {
            // Dispose the authenticator if it implements IDisposable (e.g., GssapiAuthenticator)
            (authenticator as IDisposable)?.Dispose();
        }

        return sessionLifetimeMs;
    }

    private ValueTask<ISaslAuthenticator> CreateSaslAuthenticatorAsync(CancellationToken cancellationToken)
    {
        Func<CancellationToken, ValueTask<SaslCredentials>>? provider = _options.SaslMechanism is SaslMechanism.Plain
            or SaslMechanism.ScramSha256
            or SaslMechanism.ScramSha512
            ? _options.SaslCredentialProvider
            : null;
        return provider is null
            ? new ValueTask<ISaslAuthenticator>(CreateSaslAuthenticator(_options.SaslUsername, _options.SaslPassword))
            : CreateSaslAuthenticatorFromProviderAsync(provider, cancellationToken);
    }

    private async ValueTask<ISaslAuthenticator> CreateSaslAuthenticatorFromProviderAsync(
        Func<CancellationToken, ValueTask<SaslCredentials>> provider,
        CancellationToken cancellationToken)
    {
        SaslCredentials credentials = await provider(cancellationToken).ConfigureAwait(false);
        if (credentials.Username is null || credentials.Password is null)
        {
            throw new AuthenticationException(
                ErrorCode.SaslAuthenticationFailed,
                "SASL credential provider returned invalid credentials");
        }

        return CreateSaslAuthenticator(credentials.Username, credentials.Password);
    }

    private ISaslAuthenticator CreateSaslAuthenticator(string? username, string? password)
    {
        return _options.SaslMechanism switch
        {
            SaslMechanism.Plain => new PlainAuthenticator(
                username ?? throw new InvalidOperationException("SASL username not configured"),
                password ?? throw new InvalidOperationException("SASL password not configured")),
            SaslMechanism.ScramSha256 => new ScramAuthenticator(
                SaslMechanism.ScramSha256,
                username ?? throw new InvalidOperationException("SASL username not configured"),
                password ?? throw new InvalidOperationException("SASL password not configured"),
                _options.SaslScramTokenAuth,
                _options.SaslScramMaxIterations),
            SaslMechanism.ScramSha512 => new ScramAuthenticator(
                SaslMechanism.ScramSha512,
                username ?? throw new InvalidOperationException("SASL username not configured"),
                password ?? throw new InvalidOperationException("SASL password not configured"),
                _options.SaslScramTokenAuth,
                _options.SaslScramMaxIterations),
            SaslMechanism.Gssapi => new GssapiAuthenticator(
                _options.GssapiConfig ?? throw new InvalidOperationException("GSSAPI configuration not provided"),
                _resolvedTargetHost ?? _host),
            SaslMechanism.OAuthBearer => CreateOAuthBearerAuthenticator(),
            SaslMechanism.AwsMskIam => new AwsMskIamAuthenticator(_options.AwsMskIamConfig, _host),
            _ => throw new InvalidOperationException($"Unsupported SASL mechanism: {_options.SaslMechanism}")
        };
    }

    /// <summary>
    /// Schedules re-authentication based on the broker-reported session lifetime.
    /// </summary>
    private void ScheduleReauthentication(long sessionLifetimeMs)
    {
        SaslReauthenticationConfig reauthConfig = _options.SaslReauthenticationConfig ?? new SaslReauthenticationConfig();

        if (!reauthConfig.Enabled)
        {
            LogSaslReauthenticationDisabled();
            return;
        }

        _saslSessionState = new SaslSessionState(sessionLifetimeMs, reauthConfig);

        if (!_saslSessionState.RequiresReauthentication)
        {
            LogSaslReauthenticationNotNeeded(sessionLifetimeMs);
            return;
        }

        long delayMs = _saslSessionState.ReauthenticationDelayMs;

        LogSchedulingReauthentication(sessionLifetimeMs, delayMs, _saslSessionState.ReauthenticationDeadline, BrokerId);

        ArmReauthenticationTimer(delayMs);
    }

    private void ArmReauthenticationTimer(long delayMs)
    {
        // Replace existing timer, disposing old one AFTER assignment to avoid race window
        Timer? oldTimer = _reauthTimer;
        var timer = new Timer(
            OnReauthenticationTimerElapsed,
            null,
            delayMs,
            Timeout.Infinite); // One-shot timer, re-scheduled after each re-auth attempt
        _reauthTimer = timer;
        oldTimer?.Dispose();

        // Disposal may have released the previous timer before this one was published.
        if (Volatile.Read(ref _disposed) != 0)
        {
            timer.Dispose();
        }
    }

    /// <summary>
    /// Plans the next re-authentication attempt after one failed before the exchange reached the
    /// wire (credential provider, token fetch, or admission drain). The current session stays
    /// valid until expiry, so retry with backoff inside that window. When too little of the
    /// session is left for another attempt, retire the connection so the pool opens a freshly
    /// authenticated one instead of letting the broker close it under in-flight requests.
    /// Returns the retry delay, or 0 when no retry should be armed. Call under _reauthLock and
    /// arm the timer only after releasing it, so the retry cannot fire into the guards.
    /// </summary>
    private long PlanReauthenticationRetry()
    {
        DateTimeOffset? expiry = _saslSessionState?.SessionExpiryTime;
        if (expiry is null || !IsConnected)
        {
            return 0;
        }

        int failures = ++_reauthFailures;
        long remainingMs = (long)(expiry.Value - DateTimeOffset.UtcNow).TotalMilliseconds;
        long delayMs = ComputeReauthenticationRetryDelayMs(
            remainingMs, (long)_options.RequestTimeout.TotalMilliseconds, failures);

        if (delayMs < 0)
        {
            LogRetiringConnectionAfterReauthenticationFailures(BrokerId, failures, remainingMs);
            AbortConnection(DisconnectReason.Authentication);
            return 0;
        }

        LogSchedulingReauthenticationRetry(BrokerId, failures, delayMs, remainingMs);
        return delayMs;
    }

    internal const long ReauthenticationRetryBaseDelayMs = 1_000;
    internal const long ReauthenticationRetryMinDelayMs = 100;

    /// <summary>
    /// Returns the delay before the next re-authentication attempt, or -1 when the connection
    /// should be retired instead because even the minimum delay leaves no request timeout
    /// for that attempt before the session expires.
    /// The delay doubles per consecutive failure and is capped at half the time left before the
    /// last point where an attempt can still finish within its request timeout.
    /// </summary>
    internal static long ComputeReauthenticationRetryDelayMs(long remainingMs, long requestTimeoutMs, int failures)
    {
        long usableMs = remainingMs - requestTimeoutMs;
        long backoffMs = ReauthenticationRetryBaseDelayMs << Math.Min(Math.Max(failures - 1, 0), 20);
        long delayMs = Math.Min(backoffMs, usableMs / 2);
        return delayMs < ReauthenticationRetryMinDelayMs ? -1 : delayMs;
    }

    private void OnReauthenticationTimerElapsed(object? state)
    {
        Task task = PerformReauthenticationAsync();
        if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                static (t, state) =>
                {
                    // Exception already logged inside PerformReauthenticationAsync
                    _ = t.Exception;
                },
                null,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Performs re-authentication on the existing connection (KIP-368).
    /// Re-authentication uses standard SaslHandshake + SaslAuthenticate API messages sent
    /// through the normal multiplexed pipeline, with application request admission paused
    /// until the exchange completes, as required by KIP-368.
    /// </summary>
    internal async Task PerformReauthenticationAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsConnected)
        {
            return;
        }

        if (_reauthenticating)
        {
            return;
        }

        // Only one re-authentication at a time
        try
        {
            if (!await _reauthLock.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (ObjectDisposedException)
        {
            // Connection is being disposed — abandon re-authentication silently.
            return;
        }

        long retryDelayMs = 0;
        try
        {
            _reauthenticating = true;

            LogStartingSaslReauthentication(BrokerId, _host, _port);

            // Use a timeout for re-authentication to prevent indefinite blocking
            using var timeoutCts = new CancellationTokenSource(_options.RequestTimeout);

            long sessionLifetimeMs = await PerformSaslReauthExchangeAsync(timeoutCts.Token)
                .ConfigureAwait(false);

            LogSaslReauthenticationSuccessful(BrokerId, sessionLifetimeMs);

            // Schedule the next re-authentication
            _reauthFailures = 0;
            ScheduleReauthentication(sessionLifetimeMs);
        }
        catch (Exception ex) when (Volatile.Read(ref _disposed) == 0)
        {
            LogSaslReauthenticationFailed(ex, BrokerId);

            // Credential resolution or the admission drain can fail before the wire exchange
            // starts. The current session remains usable until expiry, so retry within it.
            // Failures inside the exchange itself abort the transport before reopening
            // request admission.
            retryDelayMs = PlanReauthenticationRetry();
        }
        finally
        {
            _reauthenticating = false;
            SemaphoreHelper.ReleaseSafely(_reauthLock);
        }

        if (retryDelayMs > 0)
        {
            ArmReauthenticationTimer(retryDelayMs);
        }
    }

    /// <summary>
    /// Performs SASL re-authentication exchange using the multiplexed pipeline.
    /// Re-authentication happens after the pipeline is established, so we use the
    /// pipeline-based SendAsync rather than the direct stream methods used during initial auth.
    /// Per KIP-368, re-authentication uses standard SaslHandshake + SaslAuthenticate API messages
    /// with correlation IDs, sent as normal Kafka protocol messages.
    /// </summary>
    private async ValueTask<long> PerformSaslReauthExchangeAsync(CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("Not connected");
        }

        // Resolve dynamic credentials once per re-authentication attempt.
        ISaslAuthenticator authenticator = await CreateSaslAuthenticatorAsync(cancellationToken).ConfigureAwait(false);

        long sessionLifetimeMs = 0;
        bool exchangeStarted = false;

        try
        {
            await PrepareSaslAuthenticatorAsync(authenticator, cancellationToken).ConfigureAwait(false);
            if (_reauthenticationGate is not null)
            {
                await _reauthenticationGate.PauseAsync(cancellationToken).ConfigureAwait(false);
                await DrainResponsesBeforeReauthenticationAsync(cancellationToken).ConfigureAwait(false);
            }

            // A broker expects only SASL messages between handshake and authentication completion.
            cancellationToken.ThrowIfCancellationRequested();
            SaslHandshakeResponse handshakeResponse = await SendAsyncCore<SaslHandshakeRequest, SaslHandshakeResponse, ReauthenticationObservation>(
                new SaslHandshakeRequest { Mechanism = authenticator.MechanismName },
                1, requireReady: true, new ReauthenticationObservation(() => exchangeStarted = true),
                cancellationToken).ConfigureAwait(false);

            if (handshakeResponse.ErrorCode != ErrorCode.None)
            {
                throw new AuthenticationException(
                    $"SASL re-auth handshake failed: {handshakeResponse.ErrorCode}. " +
                    $"Supported mechanisms: {string.Join(", ", handshakeResponse.Mechanisms)}");
            }

            byte[] authBytes = authenticator.GetInitialResponse();

            // Always send the initial client response at least once (see PerformSaslExchangeAsync).
            do
            {
                byte[] sentAuthBytes = authBytes;
                SaslAuthenticateResponse authResponse;
                try
                {
                    authResponse = await SendAsyncCore<SaslAuthenticateRequest, SaslAuthenticateResponse, ReauthenticationObservation>(
                        new SaslAuthenticateRequest { AuthBytes = sentAuthBytes },
                        2, requireReady: true, default,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    SaslCredentialBuffers.Clear(sentAuthBytes);
                }

                if (authResponse.ErrorCode != ErrorCode.None)
                {
                    InvalidateRejectedOAuthBearerToken(authenticator, authResponse.ErrorCode);
                    throw new AuthenticationException(
                        authResponse.ErrorCode,
                        $"SASL re-authentication failed: {authResponse.ErrorCode}" +
                        (authResponse.ErrorMessage is not null ? $" - {authResponse.ErrorMessage}" : ""));
                }

                sessionLifetimeMs = authResponse.SessionLifetimeMs;

                if (authenticator.IsComplete)
                {
                    break;
                }

                byte[] challenge = authResponse.AuthBytes;
                byte[]? response;
                try
                {
                    response = authenticator.EvaluateChallenge(challenge);
                }
                catch (AuthenticationException)
                {
                    InvalidateRejectedOAuthBearerToken(authenticator, ErrorCode.SaslAuthenticationFailed);
                    throw;
                }

                if (response is null)
                {
                    break;
                }

                // A final client token still needs to reach the broker even if evaluating
                // the challenge marked the authenticator complete (for example GSSAPI).
                authBytes = response;
            }
            while (true);
        }
        catch (Exception ex) when (exchangeStarted)
        {
            // Failed or interrupted exchanges cannot safely resume application traffic.
            // Abort marks the connection disposed, so the outer catch will not log this failure.
            LogSaslReauthenticationFailed(ex, BrokerId);
            AbortConnection(RecordReauthenticationFailure(ex));
            throw;
        }
        finally
        {
            _reauthenticationGate?.Resume();
            (authenticator as IDisposable)?.Dispose();
        }

        return sessionLifetimeMs;
    }

    /// <summary>
    /// Counts the failures of an exchange that the send path cannot see: a rejection
    /// in the broker's answer, and the exchange deadline, which reaches it as caller cancellation.
    /// </summary>
    private DisconnectReason RecordReauthenticationFailure(Exception exception)
    {
        switch (exception)
        {
            case AuthenticationException:
                RecordRequestFailure(BrokerMetrics.ErrorAuthentication);
                return DisconnectReason.Authentication;
            case OperationCanceledException when Volatile.Read(ref _disposed) == 0:
                RecordRequestFailure(BrokerMetrics.ErrorTimeout);
                return DisconnectReason.Timeout;
            default:
                return BrokerMetrics.ClassifyRequestFailure(exception, DisconnectReason.None) switch
                {
                    BrokerMetrics.ErrorTimeout => DisconnectReason.Timeout,
                    BrokerMetrics.ErrorTransport => DisconnectReason.IoError,
                    _ => DisconnectReason.Authentication
                };
        }
    }

    private OAuthBearerAuthenticator CreateOAuthBearerAuthenticator()
    {
        // Priority: static token > token provider > config-based provider
        if (_options.OAuthBearerToken is not null)
        {
            return new OAuthBearerAuthenticator(_options.OAuthBearerToken);
        }

        if (_options.OAuthBearerTokenProvider is not null)
        {
            return new OAuthBearerAuthenticator(_options.OAuthBearerTokenProvider);
        }

        if (_options.OAuthBearerConfig is not null)
        {
            // Authentication attempts are serialized. Keep the provider (and its token cache
            // and HTTP pool) for the connection lifetime, with a fresh exchange authenticator.
            OAuthBearerTokenProvider provider = _ownedTokenProvider ??= new OAuthBearerTokenProvider(_options.OAuthBearerConfig);
            return new OAuthBearerAuthenticator(provider.GetTokenAsync);
        }

        throw new InvalidOperationException(
            "OAUTHBEARER authentication requires either OAuthBearerToken, OAuthBearerTokenProvider, or OAuthBearerConfig to be configured");
    }

    // A rejected OAUTHBEARER token must not stay cached until its client-side refresh time:
    // it may be revoked, or the broker's clock may already consider it expired.
    private static void InvalidateRejectedOAuthBearerToken(ISaslAuthenticator authenticator, ErrorCode errorCode)
    {
        if (errorCode == ErrorCode.SaslAuthenticationFailed && authenticator is OAuthBearerAuthenticator oauthAuthenticator)
        {
            oauthAuthenticator.InvalidateRejectedToken();
        }
    }

    private static async ValueTask PrepareSaslAuthenticatorAsync(
        ISaslAuthenticator authenticator,
        CancellationToken cancellationToken)
    {
        switch (authenticator)
        {
            case OAuthBearerAuthenticator oauthAuthenticator:
                await oauthAuthenticator.GetTokenAsync(cancellationToken).ConfigureAwait(false);
                break;
            case AwsMskIamAuthenticator awsMskIamAuthenticator:
                await awsMskIamAuthenticator.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async ValueTask<TResponse> SendSaslMessageAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        if (_stream is null)
        {
            throw new InvalidOperationException("Not connected");
        }

        int correlationId = NextCorrelationId();
        short headerVersion = KafkaMessageMetadata<TRequest, TResponse>.GetRequestHeaderVersion(apiVersion);

        // Write to stream directly (no pipe yet). Use the pooled serializer path instead
        // of the thread-local SASL buffer so credential-bearing requests can be cleared.
        (byte[] buffer, int totalSize) = PreSerializeRequest<TRequest, TResponse>(
            request,
            correlationId,
            apiVersion,
            headerVersion);
        bool clearSerializedArray = KafkaMessageMetadata<TRequest, TResponse>.ApiKey == ApiKey.SaslAuthenticate;
        try
        {
            await _stream.WriteAsync(buffer.AsMemory(0, totalSize), cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DekafPools.SerializationBuffers.Return(buffer, clearArray: clearSerializedArray);
        }

        // Read response
        byte[] sizeBuffer = ArrayPool<byte>.Shared.Rent(4);
        try
        {
            await ReadExactlyAsync(_stream, sizeBuffer.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
            int responseSize = BinaryPrimitives.ReadInt32BigEndian(sizeBuffer);
            ConnectionHelper.ValidateResponseFrameSize(responseSize, MaxSaslResponseFrameSize);

            byte[] responseBuffer = ArrayPool<byte>.Shared.Rent(responseSize);
            try
            {
                await ReadExactlyAsync(_stream, responseBuffer.AsMemory(0, responseSize), cancellationToken).ConfigureAwait(false);

                // Parse response header
                int responseCorrelationId = BinaryPrimitives.ReadInt32BigEndian(responseBuffer);
                if (responseCorrelationId != correlationId)
                {
                    throw new InvalidOperationException(
                        $"Correlation ID mismatch: expected {correlationId}, got {responseCorrelationId}");
                }

                // Skip response header and parse body
                short responseHeaderVersion = KafkaMessageMetadata<TRequest, TResponse>.GetResponseHeaderVersion(apiVersion);
                int offset = 4; // Correlation ID

                if (responseHeaderVersion >= 1)
                {
                    // Skip tagged fields
                    Span<byte> span = responseBuffer.AsSpan(offset);
                    (int tagCount, int bytesRead, bool tagCountSuccess) = ConnectionHelper.ReadUnsignedVarInt(span);
                    if (!tagCountSuccess)
                    {
                        throw new InvalidOperationException(
                            $"Failed to read tagged field count VarInt at offset {offset} in SASL response (buffer length: {responseSize})");
                    }

                    offset += bytesRead;

                    for (int i = 0; i < tagCount; i++)
                    {
                        span = responseBuffer.AsSpan(offset);
                        (_, int tagBytesRead, bool tagSuccess) = ConnectionHelper.ReadUnsignedVarInt(span);
                        if (!tagSuccess)
                        {
                            throw new InvalidOperationException(
                                $"Failed to read tag key VarInt at offset {offset} in SASL response (buffer length: {responseSize}, tag index: {i}/{tagCount})");
                        }

                        offset += tagBytesRead;

                        span = responseBuffer.AsSpan(offset);
                        (int size, int sizeBytesRead, bool sizeSuccess) = ConnectionHelper.ReadUnsignedVarInt(span);
                        if (!sizeSuccess)
                        {
                            throw new InvalidOperationException(
                                $"Failed to read tag size VarInt at offset {offset} in SASL response (buffer length: {responseSize}, tag index: {i}/{tagCount})");
                        }

                        offset += sizeBytesRead + size;
                    }
                }

                var reader = new KafkaProtocolReader(responseBuffer.AsMemory(offset, responseSize - offset));
                return KafkaMessageMetadata<TRequest, TResponse>.ReadResponse(ref reader, apiVersion);
            }
            finally
            {
                // Clear buffer to prevent SASL credential leakage (may contain auth tokens/session data)
                ArrayPool<byte>.Shared.Return(responseBuffer, clearArray: true);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sizeBuffer);
        }
    }

    private static async ValueTask ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[totalRead..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("Connection closed unexpectedly");
            }

            totalRead += read;
        }
    }

    /// <summary>
    /// Batch payloads shorter than this are copied into a segmented frame's metadata buffer
    /// instead of being sent as their own scatter/gather segment.
    /// </summary>
    internal const int MinimumScatterGatherPayloadLength = 4096;

    /// <summary>
    /// One part of a <see cref="SegmentedFrame"/>. A null <see cref="Array"/> marks a range of the
    /// frame's metadata buffer, whose final array is only known once framing completes because the
    /// buffer can grow while it is written.
    /// </summary>
    internal readonly struct FrameSegment
    {
        public FrameSegment(byte[]? array, int offset, int count)
        {
            Array = array;
            Offset = offset;
            Count = count;
        }

        public byte[]? Array
        {
            get;
        }

        public int Offset
        {
            get;
        }

        public int Count
        {
            get;
        }
    }

    /// <summary>
    /// A request frame made of a pooled metadata buffer and the borrowed payload buffers between
    /// its ranges, in wire order. <see cref="Return"/> releases the pooled buffers; the payload
    /// buffers stay owned by their record batches.
    /// </summary>
    internal readonly struct SegmentedFrame
    {
        private readonly byte[] _metadata;
        private readonly FrameSegment[] _segments;

        internal SegmentedFrame(byte[] metadata, FrameSegment[] segments, int segmentCount, int length)
        {
            _metadata = metadata;
            _segments = segments;
            SegmentCount = segmentCount;
            Length = length;
        }

        public int SegmentCount
        {
            get;
        }

        /// <summary>Total frame length, including the size prefix.</summary>
        public int Length
        {
            get;
        }

        public ArraySegment<byte> GetSegment(int index)
        {
            FrameSegment segment = _segments[index];
            return new ArraySegment<byte>(segment.Array ?? _metadata, segment.Offset, segment.Count);
        }

        public void Return()
        {
            // Drop the payload references so the pooled array does not keep batch buffers alive.
            System.Array.Clear(_segments, 0, SegmentCount);
            ArrayPool<FrameSegment>.Shared.Return(_segments);
            DekafPools.SerializationBuffers.Return(_metadata, clearArray: false);
        }
    }

    private struct SegmentedFrameBuilder
    {
        private const int InitialSegmentCapacity = 16;
        private FrameSegment[] _segments;
        private int _segmentCount;
        private int _metadataStart;
        private int _payloadLength;

        public SegmentedFrameBuilder(RentedBufferWriter metadata)
        {
            Metadata = metadata;
            _segments = ArrayPool<FrameSegment>.Shared.Rent(InitialSegmentCapacity);
        }

        public RentedBufferWriter Metadata
        {
            get;
        }

        public void AppendPayload(ReadOnlySequence<byte> payload)
        {
            bool copyInline = payload.Length < MinimumScatterGatherPayloadLength;
            foreach (ReadOnlyMemory<byte> memory in payload)
            {
                if (memory.IsEmpty)
                {
                    continue;
                }

                if (!copyInline && MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment))
                {
                    AddMetadataSegment();
                    Add(new FrameSegment(segment.Array, segment.Offset, segment.Count));
                    _payloadLength = checked(_payloadLength + segment.Count);
                    _metadataStart = Metadata.WrittenCount;
                }
                else
                {
                    Metadata.Write(memory.Span);
                }
            }
        }

        public SegmentedFrame Complete(int expectedLength)
        {
            AddMetadataSegment();
            int length = checked(Metadata.WrittenCount + _payloadLength);
            if (length != expectedLength)
            {
                throw new KafkaException(
                    ErrorCode.CorruptMessage,
                    $"PRODUCE segmented frame mismatch: framed {expectedLength} bytes but segments total {length} bytes.");
            }

            (byte[] metadata, _) = Metadata.DetachBuffer();
            Metadata.Dispose();
            BinaryPrimitives.WriteInt32BigEndian(metadata, length - MessageSizePrefixLength);
            return new SegmentedFrame(metadata, _segments, _segmentCount, length);
        }

        public void Abandon()
        {
            Metadata.Dispose();
            System.Array.Clear(_segments, 0, _segmentCount);
            ArrayPool<FrameSegment>.Shared.Return(_segments);
        }

        private void AddMetadataSegment()
        {
            int end = Metadata.WrittenCount;
            if (end > _metadataStart)
            {
                Add(new FrameSegment(null, _metadataStart, end - _metadataStart));
                _metadataStart = end;
            }
        }

        private void Add(FrameSegment segment)
        {
            if (_segmentCount == _segments.Length)
            {
                FrameSegment[] grown = ArrayPool<FrameSegment>.Shared.Rent(_segments.Length * 2);
                _segments.AsSpan(0, _segmentCount).CopyTo(grown);
                System.Array.Clear(_segments, 0, _segmentCount);
                ArrayPool<FrameSegment>.Shared.Return(_segments);
                _segments = grown;
            }

            _segments[_segmentCount++] = segment;
        }
    }

    internal sealed class SocketScatterGatherSender : IValueTaskSource<int>, IDisposable
    {
        internal const int MaximumSegmentsPerSend = 16;
        private readonly SocketAsyncEventArgs _eventArgs = new();
        private int _pendingSegmentIndex;
        private int _pendingSegmentOffset;
        private ManualResetValueTaskSourceCore<int> _core = new()
        {
            RunContinuationsAsynchronously = true
        };

        public SocketScatterGatherSender(int pendingSegmentCapacity = MaximumSegmentsPerSend)
        {
            _eventArgs.Completed += CompleteSend;
            PendingSegments = new List<ArraySegment<byte>>(
                Math.Max(MaximumSegmentsPerSend, pendingSegmentCapacity));
        }

        public List<ArraySegment<byte>> PendingSegments
        {
            get;
        }
        public List<ArraySegment<byte>> Segments
        {
            get;
        } = new(MaximumSegmentsPerSend);

        public bool HasPendingSegments => _pendingSegmentIndex < PendingSegments.Count;

        /// <summary>Pending segments sent completely since <see cref="BeginPendingSend"/>.</summary>
        public int PendingSegmentIndex => _pendingSegmentIndex;

        /// <summary>Exclusive end, in <see cref="PendingSegments"/>, of the loaded <see cref="SendWindow"/>.</summary>
        public int SendWindowEndSegment => Math.Min(PendingSegments.Count, _pendingSegmentIndex + MaximumSegmentsPerSend);

        public void EnsurePendingSegmentCapacity(int capacity)
        {
            if (PendingSegments.Capacity < capacity)
            {
                PendingSegments.Capacity = capacity;
            }
        }

        public void BeginPendingSend()
        {
            _pendingSegmentIndex = 0;
            _pendingSegmentOffset = 0;
        }

        /// <summary>
        /// The list the next <see cref="SendAsync"/> hands to the socket: <see cref="PendingSegments"/>
        /// itself when the whole frame fits one send and nothing has been sent yet, otherwise
        /// <see cref="Segments"/>. <see cref="SocketAsyncEventArgs.BufferList"/> copies the list it is
        /// given, so passing the pending list directly is safe.
        /// </summary>
        public List<ArraySegment<byte>> SendWindow
        {
            get; private set;
        } = null!;

        public void LoadSendWindow()
        {
            if (_pendingSegmentIndex == 0
                && _pendingSegmentOffset == 0
                && PendingSegments.Count <= MaximumSegmentsPerSend)
            {
                SendWindow = PendingSegments;
                return;
            }

            SendWindow = Segments;
            Segments.Clear();
            int end = Math.Min(
                PendingSegments.Count,
                _pendingSegmentIndex + MaximumSegmentsPerSend);
            for (int i = _pendingSegmentIndex; i < end; i++)
            {
                ArraySegment<byte> segment = PendingSegments[i];
                if (i == _pendingSegmentIndex && _pendingSegmentOffset > 0)
                {
                    segment = new ArraySegment<byte>(
                        segment.Array!,
                        segment.Offset + _pendingSegmentOffset,
                        segment.Count - _pendingSegmentOffset);
                }

                Segments.Add(segment);
            }
        }

        public void ConsumeSentBytes(int bytesSent)
        {
            while (bytesSent > 0)
            {
                ArraySegment<byte> segment = PendingSegments[_pendingSegmentIndex];
                int remaining = segment.Count - _pendingSegmentOffset;
                if (bytesSent < remaining)
                {
                    _pendingSegmentOffset += bytesSent;
                    return;
                }

                bytesSent -= remaining;
                _pendingSegmentIndex++;
                _pendingSegmentOffset = 0;
            }
        }

        public ValueTask<int> SendAsync(Socket socket)
        {
            Debug.Assert(_eventArgs.BufferList is null, "Scatter/gather sender reused before completion");
            _core.Reset();
            _eventArgs.BufferList = SendWindow;
            _eventArgs.SocketFlags = SocketFlags.None;

            try
            {
                if (socket.SendAsync(_eventArgs))
                {
                    return new ValueTask<int>(this, _core.Version);
                }

                int bytesTransferred = GetSynchronousResult();
                _eventArgs.BufferList = null;
                return new ValueTask<int>(bytesTransferred);
            }
            catch
            {
                _eventArgs.BufferList = null;
                throw;
            }
        }

        private int GetSynchronousResult()
        {
            if (_eventArgs.SocketError != SocketError.Success)
            {
                throw new SocketException((int)_eventArgs.SocketError);
            }

            return _eventArgs.BytesTransferred;
        }

        private void CompleteSend(object? sender, SocketAsyncEventArgs eventArgs)
        {
            eventArgs.BufferList = null;
            if (eventArgs.SocketError == SocketError.Success)
            {
                _core.SetResult(eventArgs.BytesTransferred);
            }
            else
            {
                _core.SetException(new SocketException((int)eventArgs.SocketError));
            }
        }

        public int GetResult(short token)
        {
            return _core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
        }

        private int _disposeCount;

        /// <summary>How many times <see cref="Dispose"/> ran; lets tests check single ownership.</summary>
        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            _eventArgs.Completed -= CompleteSend;
            _eventArgs.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        return new(EnsureDisposeStarted(
            Volatile.Read(ref _idleClose) != 0 ? DisconnectReason.Idle : DisconnectReason.ClientClose));
    }

    private Task EnsureDisposeStarted(DisconnectReason reason)
    {
        lock (_disposeGate)
        {
            return _disposeTask ??= DisposeCoreAsync(reason);
        }
    }

    private async Task DisposeCoreAsync(DisconnectReason reason)
    {
        MarkDisposed(reason);
        Volatile.Write(ref _connected, 0);
        CancelPendingRequestSlotWaiters();

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            int pendingRequestCount = GetPendingRequestCount();
            LogConnectionDisposing(BrokerId, pendingRequestCount);
        }

        _receiveCts?.Cancel();
        // Reads are not cancellable — abort the read source so an in-flight
        // ResponseFrameReader read faults and the receive loop observes the
        // cancellation promptly instead of waiting for the fallback timeout below.
        _frameReader?.Abort();

        if (_receiveTask is not null)
        {
            try
            {
                await _receiveTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The receive loop did not exit within 5 seconds despite the aborted
                // source. Nothing further can unblock it — proceed with best-effort
                // disposal (the reader skips buffer recycling while a read is in flight).
                LogReceiveLoopShutdownFailed(ex, BrokerId);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _receiveCts?.Dispose();
        _receiveTimeoutTimer?.Dispose();

        // Return the reader's pooled buffers. Normally a no-op (the receive loop's finally
        // block already disposed it); covers connections that never started a receive loop.
        // If a source read is somehow still in flight (hung teardown above), the reader
        // internally skips buffer returns rather than recycling memory a stray receive
        // could still write into.
        _frameReader?.Dispose();

        // Source teardown, mirroring the old pipe owners: TLS disposes the SslStream first
        // (best-effort close_notify, cascades to the inner NetworkStream via
        // leaveInnerStreamOpen: false), then the socket. Plain TCP closes the socket and
        // then the NetworkStream wrapper (created with ownsSocket: false). Streams injected
        // by tests (no TLS flag) take the plain branch, which also disposes them.
        if (_isTls && _stream is not null)
        {
            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // The socket may already have been aborted (receive timeout/disposal wake).
            }

            _socket?.Dispose();
        }
        else
        {
            _socket?.Dispose();
            _stream?.Dispose();
        }

        // Placed after reader/source teardown so all outstanding IMemoryOwner<byte> objects
        // are returned before the pool is released for GC.
        // Only dispose per-connection pools — shared pools are owned by the ConnectionPool.
        if (_sharedPipeMemoryPool is null)
        {
            _pipeMemoryPool?.Dispose();
        }

        _reauthTimer?.Dispose();
        _reauthLock.Dispose();
        _connectLock.Dispose();
        // The sender is shared by segmented writes. Claim it without taking _writeLock, so
        // background write-failure disposal cannot transiently reacquire _writeLock after the
        // faulted writer releases it. An idle sender is disposed here; an active writer sees the
        // disposed state when its send unwinds and disposes the sender itself.
        if (Interlocked.Exchange(ref _scatterGatherSenderState, ScatterGatherSenderDisposed) == ScatterGatherSenderIdle)
        {
            _scatterGatherSender?.Dispose();
        }

        // Do not dispose either write semaphore here. Writers queued before disposal must still
        // acquire them, observe the disposed connection, and release them from finally blocks.
        _ownedTokenProvider?.Dispose();

        // Dispose certificates loaded from files
        TlsCertificateLoader.DisposeAll(_loadedCaCertificates);
        TlsCertificateLoader.DisposeAll(_loadedClientCertificates);

        FailAllPendingRequests(new ObjectDisposedException(nameof(KafkaConnection)));
        Task pendingRequestsDrained = WaitForPendingRequestsDrainedAsync();

        Volatile.Read(ref PendingRequestDrainStartedTestHook)?.Invoke();

        // Each registered request has an owning send path that removes and returns its
        // source after observing completion. Wait for those owners; resetting sources here
        // would invalidate delayed ValueTask awaiters. _pendingRequestSlotCts and the slot
        // waiter semaphore are not disposed: neither holds a timer or wait handle, and a send
        // that raced disposal may still link to the token or release a slot.
        await pendingRequestsDrained.ConfigureAwait(false);

        _cancelledCorrelationIds.Clear();
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Debug, Message = "Connecting to {Host}:{Port}")]
    private partial void LogConnecting(string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Connected to {Host}:{Port}")]
    private partial void LogConnected(string host, int port);

    internal const int SendingRequestEventId = 1001;
    internal const int RequestSentWaitingForResponseEventId = 1002;

    [LoggerMessage(
        EventId = SendingRequestEventId,
        EventName = "SendingRequest",
        Level = LogLevel.Debug,
        Message = "Sending {ApiKey} request (correlation {CorrelationId}, version {Version}) to {Host}:{Port}")]
    private partial void LogSendingRequest(ApiKey apiKey, int correlationId, short version, string host, int port);

    [LoggerMessage(
        EventId = RequestSentWaitingForResponseEventId,
        EventName = "RequestSentWaitingForResponse",
        Level = LogLevel.Debug,
        Message = "Request sent, waiting for response (correlation {CorrelationId})")]
    private partial void LogRequestSentWaitingForResponse(int correlationId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Sending fire-and-forget {ApiKey} request (correlation {CorrelationId}, version {Version}) to {Host}:{Port}")]
    private partial void LogSendingFireAndForgetRequest(ApiKey apiKey, int correlationId, short version, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Fire-and-forget request sent (correlation {CorrelationId})")]
    private partial void LogFireAndForgetRequestSent(int correlationId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Waiting for response (correlation {CorrelationId})")]
    private partial void LogWaitingForResponse(int correlationId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Response received for correlation {CorrelationId}")]
    private partial void LogResponseReceived(int correlationId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Flush timeout after {Timeout}ms for request {CorrelationId} to broker {BrokerId}")]
    private partial void LogFlushTimeout(double timeout, int correlationId, int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to dispose connection to broker {BrokerId} after a write failure")]
    private partial void LogWriteAbortDisposeFailed(Exception ex, int brokerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Abandoned frame write for request {CorrelationId} to broker {BrokerId} completed; connection remains usable")]
    private partial void LogAbandonedWriteCompleted(int correlationId, int brokerId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Abandoned frame write for request {CorrelationId} to broker {BrokerId} still incomplete after a further {Timeout}ms; aborting connection")]
    private partial void LogAbandonedWriteStuck(double timeout, int correlationId, int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Receive loop started for {Host}:{Port}")]
    private partial void LogReceiveLoopStarted(string host, int port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Receive timeout after {Timeout}ms on broker {BrokerId} - marking connection as failed")]
    private partial void LogReceiveTimeout(double timeout, int brokerId);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Received {Length} bytes from {Host}:{Port}")]
    private partial void LogReceivedBytes(long length, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Received response for correlation ID {CorrelationId}, {Length} bytes")]
    private partial void LogReceivedResponse(int correlationId, int length);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Received late response for cancelled/timed-out correlation ID {CorrelationId}, discarding")]
    private partial void LogLateResponseForCancelledRequest(int correlationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Received response for unknown correlation ID {CorrelationId}")]
    private partial void LogUnknownCorrelationId(int correlationId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Receive loop completed (connection closed) for {Host}:{Port}")]
    private partial void LogReceiveLoopCompleted(string host, int port);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error in receive loop")]
    private partial void LogReceiveLoopError(Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Receive loop ended before first response from {Host}:{Port}; broker may still be starting")]
    private partial void LogReceiveLoopEndedBeforeFirstResponse(Exception ex, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Starting SASL authentication with mechanism {Mechanism}")]
    private partial void LogStartingSaslAuthentication(SaslMechanism mechanism);

    [LoggerMessage(Level = LogLevel.Information, Message = "SASL authentication successful with mechanism {Mechanism}")]
    private partial void LogSaslAuthenticationSuccessful(SaslMechanism mechanism);

    [LoggerMessage(Level = LogLevel.Debug, Message = "SASL handshake successful, starting authentication")]
    private partial void LogSaslHandshakeSuccessful();

    [LoggerMessage(Level = LogLevel.Debug, Message = "SASL re-authentication is disabled")]
    private partial void LogSaslReauthenticationDisabled();

    [LoggerMessage(Level = LogLevel.Debug, Message = "SASL re-authentication not needed: sessionLifetimeMs={SessionLifetimeMs}")]
    private partial void LogSaslReauthenticationNotNeeded(long sessionLifetimeMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "SASL session lifetime is {SessionLifetimeMs}ms. Scheduling re-authentication in {DelayMs}ms (at {ReauthTime}) for broker {BrokerId}")]
    private partial void LogSchedulingReauthentication(long sessionLifetimeMs, long delayMs, DateTimeOffset? reauthTime, int brokerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Starting SASL re-authentication for broker {BrokerId} at {Host}:{Port}")]
    private partial void LogStartingSaslReauthentication(int brokerId, string host, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "SASL re-authentication successful for broker {BrokerId}. New session lifetime: {SessionLifetimeMs}ms")]
    private partial void LogSaslReauthenticationSuccessful(int brokerId, long sessionLifetimeMs);

    [LoggerMessage(Level = LogLevel.Error, Message = "SASL re-authentication failed for broker {BrokerId}")]
    private partial void LogSaslReauthenticationFailed(Exception ex, int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retrying SASL re-authentication for broker {BrokerId} in {DelayMs}ms after {Failures} failed attempt(s); session expires in {RemainingMs}ms")]
    private partial void LogSchedulingReauthenticationRetry(int brokerId, int failures, long delayMs, long remainingMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retiring connection to broker {BrokerId}: SASL re-authentication failed {Failures} time(s) and the session expires in {RemainingMs}ms")]
    private partial void LogRetiringConnectionAfterReauthenticationFailures(int brokerId, int failures, long remainingMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Disposing connection to broker {BrokerId}: {PendingRequestCount} pending requests")]
    private partial void LogConnectionDisposing(int brokerId, int pendingRequestCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Receive loop for broker {BrokerId} did not exit within 5s timeout during disposal")]
    private partial void LogReceiveLoopShutdownFailed(Exception ex, int brokerId);

    #endregion
}

/// <summary>
/// Connection options.
/// </summary>
public sealed class ConnectionOptions
{
    /// <summary>
    /// Whether to use TLS.
    /// </summary>
    public bool UseTls
    {
        get; init;
    }

    /// <summary>
    /// TLS configuration for SSL/mTLS connections.
    /// When set, <see cref="UseTls"/> is automatically treated as true.
    /// </summary>
    public TlsConfig? TlsConfig
    {
        get; init;
    }

    /// <summary>
    /// Custom certificate validation callback.
    /// </summary>
    public RemoteCertificateValidationCallback? RemoteCertificateValidationCallback
    {
        get; init;
    }

    /// <summary>
    /// SASL authentication mechanism.
    /// </summary>
    public SaslMechanism SaslMechanism
    {
        get; init;
    } = SaslMechanism.None;

    /// <summary>
    /// SASL username for PLAIN and SCRAM authentication.
    /// </summary>
    public string? SaslUsername
    {
        get; init;
    }

    /// <summary>
    /// SASL password for PLAIN and SCRAM authentication.
    /// </summary>
    public string? SaslPassword
    {
        get; init;
    }

    /// <summary>
    /// Dynamic credential provider for PLAIN and SCRAM authentication.
    /// Invoked once for each initial authentication and re-authentication attempt.
    /// </summary>
    public Func<CancellationToken, ValueTask<SaslCredentials>>? SaslCredentialProvider
    {
        get; init;
    }

    /// <summary>
    /// Whether SCRAM authentication uses Kafka delegation token credentials.
    /// </summary>
    public bool SaslScramTokenAuth
    {
        get; init;
    }

    private int _saslScramMaxIterations = ScramAuthenticator.DefaultMaxIterations;

    /// <summary>
    /// Maximum server-requested SCRAM PBKDF2 iterations. Defaults to 1,000,000.
    /// Must be positive; raise deliberately when a broker uses a higher count.
    /// Applies to both password and delegation-token SCRAM authentication.
    /// </summary>
    public int SaslScramMaxIterations
    {
        get
        {
            return _saslScramMaxIterations;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _saslScramMaxIterations = value;
        }
    }

    /// <summary>
    /// GSSAPI (Kerberos) configuration. Required when SaslMechanism is Gssapi.
    /// </summary>
    public GssapiConfig? GssapiConfig
    {
        get; init;
    }

    /// <summary>
    /// OAuth bearer configuration for OAUTHBEARER authentication.
    /// </summary>
    public OAuthBearerConfig? OAuthBearerConfig
    {
        get; init;
    }

    /// <summary>
    /// Custom OAuth bearer token provider function for OAUTHBEARER authentication.
    /// Takes precedence over <see cref="OAuthBearerConfig"/> if both are specified.
    /// </summary>
    public Func<CancellationToken, ValueTask<OAuthBearerToken>>? OAuthBearerTokenProvider
    {
        get; init;
    }

    /// <summary>
    /// Static OAuth bearer token for OAUTHBEARER authentication.
    /// Use this for pre-obtained tokens; for dynamic token retrieval, use OAuthBearerTokenProvider instead.
    /// </summary>
    public OAuthBearerToken? OAuthBearerToken
    {
        get; init;
    }

    /// <summary>
    /// AWS_MSK_IAM configuration.
    /// </summary>
    public AwsMskIamConfig? AwsMskIamConfig
    {
        get; init;
    }

    /// <summary>
    /// SASL re-authentication configuration (KIP-368).
    /// When enabled (default), connections will proactively re-authenticate
    /// before SASL session credentials expire.
    /// </summary>
    public SaslReauthenticationConfig? SaslReauthenticationConfig
    {
        get; init;
    }

    /// <summary>
    /// Send buffer size in bytes.
    /// </summary>
    public int SendBufferSize
    {
        get; init;
    }

    /// <summary>
    /// Receive buffer size in bytes.
    /// </summary>
    public int ReceiveBufferSize
    {
        get; init;
    }

    /// <summary>
    /// Whether to enable TCP keepalive on broker sockets.
    /// </summary>
    public bool EnableTcpKeepAlive
    {
        get; init;
    } = DefaultEnableTcpKeepAlive;

    /// <summary>
    /// Idle time before TCP keepalive probes start. Unsupported platforms ignore this.
    /// </summary>
    public TimeSpan TcpKeepAliveTime
    {
        get; init;
    } = DefaultTcpKeepAliveTime;

    /// <summary>
    /// Interval between TCP keepalive probes. Unsupported platforms ignore this.
    /// </summary>
    public TimeSpan TcpKeepAliveInterval
    {
        get; init;
    } = DefaultTcpKeepAliveInterval;

    /// <summary>
    /// Number of TCP keepalive probes before the connection is considered dead.
    /// Unsupported platforms ignore this.
    /// </summary>
    public int TcpKeepAliveRetryCount
    {
        get; init;
    } = DefaultTcpKeepAliveRetryCount;

    /// <summary>
    /// Minimum segment size for pipe.
    /// No longer used: the receive path reads frames directly into pooled response
    /// buffers instead of going through a pipe. Retained for compatibility.
    /// </summary>
    public int MinimumSegmentSize
    {
        get; init;
    } = 4096;

    /// <summary>
    /// Minimum read size for pipe reader.
    /// No longer used: the receive path reads frames directly into pooled response
    /// buffers instead of going through a pipe. Retained for compatibility.
    /// </summary>
    public int MinimumReadSize
    {
        get; init;
    } = 256;

    /// <summary>
    /// Initial socket connection setup timeout.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.ms</c>.
    /// </summary>
    public TimeSpan ConnectionTimeout
    {
        get; init;
    } = DefaultConnectionTimeout;

    /// <summary>
    /// Maximum socket connection setup timeout after consecutive failures.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.max.ms</c>.
    /// Defaults to <see cref="ConnectionTimeout"/> to preserve fixed-timeout behavior.
    /// </summary>
    public TimeSpan ConnectionTimeoutMax
    {
        get
        {
            return _connectionTimeoutMax ?? ConnectionTimeout;
        }
        init
        {
            _connectionTimeoutMax = value;
        }
    }

    /// <summary>
    /// Request timeout.
    /// </summary>
    public TimeSpan RequestTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Initial delay before reconnecting to a broker after a connection failure.
    /// Equivalent to Kafka's <c>reconnect.backoff.ms</c>. Set to zero to disable the delay.
    /// </summary>
    public TimeSpan ReconnectBackoff
    {
        get; init;
    } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Maximum delay before reconnecting to a broker after repeated connection failures.
    /// Equivalent to Kafka's <c>reconnect.backoff.max.ms</c>.
    /// </summary>
    public TimeSpan ReconnectBackoffMax
    {
        get; init;
    } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Maximum idle time before an unused connection is closed. Set to -1 to disable.
    /// </summary>
    public int ConnectionsMaxIdleMs
    {
        get
        {
            return _connectionsMaxIdleMs;
        }
        init
        {
            _connectionsMaxIdleMs = ValidateConnectionsMaxIdleMs(value, nameof(ConnectionsMaxIdleMs));
        }
    }

    /// <summary>
    /// Maximum in-flight requests per connection. Used internally to derive pool sizes.
    /// </summary>
    internal int MaxInFlightRequestsPerConnection
    {
        get; init;
    } = 5;

    /// <summary>
    /// Controls how broker hostnames are resolved before connecting.
    /// </summary>
    public ClientDnsLookup ClientDnsLookup
    {
        get; init;
    } = ClientDnsLookup.UseAllDnsIps;

    /// <summary>
    /// Proxy used to reach brokers. When set, every broker connection dials the proxy, which opens
    /// the tunnel to the broker hostname and port and resolves broker DNS, so
    /// <see cref="ClientDnsLookup"/> applies only to the proxy host. TLS SNI and certificate
    /// validation use the broker hostname unless <see cref="Security.TlsConfig.TargetHost"/> overrides it.
    /// </summary>
    public ProxyConfig? Proxy
    {
        get; init;
    }

    /// <summary>
    /// DNS resolver used by connections. Internal for deterministic tests.
    /// </summary>
    internal ClientDnsEndpointResolver DnsResolver
    {
        get; init;
    } = ClientDnsEndpointResolver.Default;

    internal const int DefaultConnectionsMaxIdleMs = 540000;
    internal static readonly TimeSpan DefaultConnectionTimeout = TimeSpan.FromSeconds(30);
    internal const bool DefaultEnableTcpKeepAlive = true;
    internal static readonly TimeSpan DefaultTcpKeepAliveTime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan DefaultTcpKeepAliveInterval = TimeSpan.FromSeconds(30);
    internal const int DefaultTcpKeepAliveRetryCount = 3;

    internal static int ValidateConnectionsMaxIdleMs(int value, string paramName)
    {
        if (value < -1)
        {
            throw new ArgumentOutOfRangeException(paramName, "ConnectionsMaxIdleMs must be -1 or greater.");
        }

        return value;
    }

    internal static int ToConnectionsMaxIdleMs(TimeSpan value, string paramName)
    {
        if (value == Timeout.InfiniteTimeSpan)
        {
            return -1;
        }

        if (value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                "Connections max idle must be non-negative, or Timeout.InfiniteTimeSpan to disable.");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(value.TotalMilliseconds, int.MaxValue, paramName);
        return (int)value.TotalMilliseconds;
    }

    private readonly int _connectionsMaxIdleMs = DefaultConnectionsMaxIdleMs;
    private readonly TimeSpan? _connectionTimeoutMax;
}

/// <summary>
/// An adaptive pool for response buffers whose maximum array size derives from consumer
/// configuration (e.g., <c>FetchMaxBytes</c>). This replaces the previous static
/// <c>ArrayPool&lt;byte&gt;</c> so that large multi-partition fetch responses are pooled
/// instead of falling through to unpooled LOH allocations.
/// </summary>
internal sealed class ResponseBufferPool
{
    // Managed arrays at or above this size enter the LOH and force full collections while
    // high-throughput consumers warm their response-buffer buckets.
    internal const int NativeMemoryThresholdBytes = 85_000;

    /// <summary>
    /// Overhead bytes added to <c>FetchMaxBytes</c> to account for Kafka protocol framing
    /// (message size prefix, response headers, tagged fields, per-partition overhead).
    /// </summary>
    internal const int ProtocolOverheadBytes = 1024 * 1024; // 1 MB

    /// <summary>
    /// Default maximum array length when no consumer configuration is available.
    /// Matches the previous static pool size (16 MB).
    /// </summary>
    internal const int DefaultMaxArrayLength = 16 * 1024 * 1024;
    private const int SizeTierBytes = 1024 * 1024;

    /// <summary>
    /// Managed arrays retained per size bucket by the default pools. Every connection in the
    /// process shares these buckets, so the depth covers copies that several connections hold
    /// at the same time; a shallower bucket overflows and allocates under that load. Managed
    /// response arrays are smaller than <see cref="NativeMemoryThresholdBytes"/>, which bounds
    /// what a full bucket retains.
    /// </summary>
    private const int DefaultManagedArraysPerBucket = 32;

    /// <summary>
    /// Native buffers (large fetch-sized responses) retained by the default pools.
    /// </summary>
    private const int DefaultMaxRetainedNativeBuffers = 4;
#if !NETSTANDARD2_0
    private const long NativeMemoryPressureRefreshMilliseconds = 1_000;
#endif
    /// <summary>
    /// Default shared instance used by producers, admin clients, and connections
    /// that don't have consumer-specific configuration.
    /// </summary>
    internal static readonly ResponseBufferPool Default = new(
        DefaultMaxArrayLength,
        DefaultManagedArraysPerBucket,
        maxRetainedNativeBuffers: DefaultMaxRetainedNativeBuffers,
        monitorNativeMemoryPressure: true);
    // Native capacities are powers of two from the smallest one a native frame can need
    // (NativeMemoryThresholdBytes rounds up to 128 KiB) to 1 GiB. A larger frame gets an
    // exact allocation that is freed on return instead of being retained.
    private const int MinNativeBucketShift = 17;
    private const int MaxNativeBucketShift = 30;
    internal const int MinNativeBucketCapacity = 1 << MinNativeBucketShift;
    internal const int MaxNativeBucketCapacity = 1 << MaxNativeBucketShift;
    private static readonly ConcurrentDictionary<
        (int MaxArrayLength, int ManagedArraysPerBucket, int MaxRetainedNativeBuffers),
        ResponseBufferPool>
        s_sharedPools = new();
    // Created on first return, so a pool that only sees managed frames allocates none.
    private readonly NativeBufferBucket?[] _nativeBuckets =
        new NativeBufferBucket?[MaxNativeBucketShift - MinNativeBucketShift + 1];
    private int _retainedNativeBufferCount;
    private int _highNativeMemoryPressure;
#if !NETSTANDARD2_0
    private long _nextNativeMemoryPressureRefresh;
    private readonly bool _monitorNativeMemoryPressure;
#endif

    internal ArrayPool<byte> Pool
    {
        get;
    }
    internal int MaxArrayLength
    {
        get;
    }
    internal int ManagedArraysPerBucket
    {
        get;
    }
    internal int MaxRetainedNativeBuffers
    {
        get;
    }
    internal int RetainedNativeBufferCount => Volatile.Read(ref _retainedNativeBufferCount);

    internal ResponseBufferPool(
        int maxArrayLength,
        int managedArraysPerBucket = DefaultManagedArraysPerBucket,
        int? maxRetainedNativeBuffers = null,
        bool monitorNativeMemoryPressure = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(managedArraysPerBucket);
        int nativeRetentionLimit = ResolveNativeRetentionLimit(managedArraysPerBucket, maxRetainedNativeBuffers);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nativeRetentionLimit);
        MaxArrayLength = maxArrayLength;
        ManagedArraysPerBucket = managedArraysPerBucket;
        MaxRetainedNativeBuffers = nativeRetentionLimit;
#if !NETSTANDARD2_0
        _monitorNativeMemoryPressure = monitorNativeMemoryPressure;
#endif
        Pool = ArrayPool<byte>.Create(
            maxArrayLength: maxArrayLength,
            maxArraysPerBucket: managedArraysPerBucket);
    }

    /// <summary>
    /// Returns a process-shared <see cref="ResponseBufferPool"/> sized for the given
    /// <c>FetchMaxBytes</c> configuration. The pool's max array length is rounded up to
    /// a MiB tier after adding protocol overhead, with a minimum of <see cref="DefaultMaxArrayLength"/>.
    /// </summary>
    internal static ResponseBufferPool Create(
        int fetchMaxBytes,
        int managedArraysPerBucket = DefaultManagedArraysPerBucket,
        int? maxRetainedNativeBuffers = null)
    {
        int maxArrayLength = ComputeMaxArrayLength(fetchMaxBytes);
        int nativeRetentionLimit = ResolveNativeRetentionLimit(managedArraysPerBucket, maxRetainedNativeBuffers);
        return maxArrayLength == DefaultMaxArrayLength
            && managedArraysPerBucket == DefaultManagedArraysPerBucket
            && nativeRetentionLimit == DefaultMaxRetainedNativeBuffers
            ? Default
            : s_sharedPools.GetOrAdd(
                (maxArrayLength, managedArraysPerBucket, nativeRetentionLimit),
                static configuration => new ResponseBufferPool(
                    configuration.MaxArrayLength,
                    configuration.ManagedArraysPerBucket,
                    configuration.MaxRetainedNativeBuffers,
                    monitorNativeMemoryPressure: true));
    }

    // An explicit managed depth also bounds native retention unless the caller sets it; the
    // default managed depth keeps the shallower default native retention.
    private static int ResolveNativeRetentionLimit(int managedArraysPerBucket, int? maxRetainedNativeBuffers)
    {
        return maxRetainedNativeBuffers
            ?? (managedArraysPerBucket == DefaultManagedArraysPerBucket
                ? DefaultMaxRetainedNativeBuffers
                : managedArraysPerBucket);
    }

    internal static int ComputeMaxArrayLength(int fetchMaxBytes)
    {
        // Use long arithmetic to avoid silent overflow when fetchMaxBytes is near int.MaxValue
        long requiredLength = Math.Min((long)fetchMaxBytes + ProtocolOverheadBytes, int.MaxValue);
        int tieredLength = RoundUpToMiBTier(requiredLength);
        return Math.Max(tieredLength, DefaultMaxArrayLength);
    }

    private static int RoundUpToMiBTier(long value)
    {
        if (value >= int.MaxValue)
        {
            return int.MaxValue;
        }

        long rounded = ((value + SizeTierBytes - 1) / SizeTierBytes) * SizeTierBytes;
        return rounded >= int.MaxValue ? int.MaxValue : (int)rounded;
    }

    /// <summary>
    /// Copies a frame smaller than <see cref="NativeMemoryThresholdBytes"/> into a pooled array.
    /// </summary>
    internal PooledResponseBuffer CopyToPooledBuffer(ReadOnlySpan<byte> frame)
    {
        Debug.Assert(frame.Length < NativeMemoryThresholdBytes);
        byte[] array = Pool.Rent(frame.Length);
        frame.CopyTo(array);
        return new PooledResponseBuffer(array, frame.Length, isPooled: true, pool: this);
    }

    internal NativeResponseBuffer RentNative(int minimumLength)
    {
        if (minimumLength > MaxNativeBucketCapacity)
        {
            return NativeResponseBuffer.Rent(this, Marshal.AllocHGlobal(minimumLength), minimumLength);
        }

        int capacity = GetNativeBucketCapacity(minimumLength);
        return NativeResponseBuffer.Rent(this, RentNativePointer(capacity), capacity);
    }

    /// <summary>
    /// Takes a retained buffer of exactly <paramref name="capacity"/> bytes, a bucket capacity,
    /// or allocates one. The caller returns it with <see cref="ReturnNative"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal nint RentNativePointer(int capacity)
    {
        NativeBufferBucket? bucket = Volatile.Read(ref _nativeBuckets[GetNativeBucketIndex(capacity)]);
        if (bucket is not null && bucket.TryRent(out nint pointer))
        {
            Interlocked.Decrement(ref _retainedNativeBufferCount);
            return pointer;
        }

        return Marshal.AllocHGlobal(capacity);
    }

    internal void ReturnNative(IntPtr pointer, int capacity)
    {
#if !NETSTANDARD2_0
        RefreshNativeMemoryPressure();
#endif
        if (capacity > MaxNativeBucketCapacity || Volatile.Read(ref _highNativeMemoryPressure) != 0)
        {
            Marshal.FreeHGlobal(pointer);
            return;
        }

        if (Interlocked.Increment(ref _retainedNativeBufferCount) > MaxRetainedNativeBuffers)
        {
            Interlocked.Decrement(ref _retainedNativeBufferCount);
            Marshal.FreeHGlobal(pointer);
            return;
        }

        Debug.Assert(
            capacity == GetNativeBucketCapacity(capacity),
            "Native buffers up to the largest bucket have a bucket capacity.");
        if (!GetOrCreateNativeBucket(GetNativeBucketIndex(capacity)).TryReturn(pointer))
        {
            // The retained count bounds every bucket, so this only happens while a concurrent
            // rent has claimed the slot this return needs but not yet released it.
            Interlocked.Decrement(ref _retainedNativeBufferCount);
            Marshal.FreeHGlobal(pointer);
            return;
        }

        // Pressure can begin after the first check but before this buffer is published.
        if (Volatile.Read(ref _highNativeMemoryPressure) != 0)
        {
            TrimNativeBuffers();
        }
    }

    internal int TrimNativeBuffers()
    {
        int released = 0;
        foreach (NativeBufferBucket? bucket in _nativeBuckets)
        {
            if (bucket is not null)
            {
                released += bucket.Trim();
            }
        }

        if (released > 0)
        {
            Interlocked.Add(ref _retainedNativeBufferCount, -released);
        }

        return released;
    }

    internal static bool IsHighMemoryLoad(long memoryLoadBytes, long highMemoryLoadThresholdBytes)
    {
        return highMemoryLoadThresholdBytes > 0 && memoryLoadBytes >= highMemoryLoadThresholdBytes;
    }

    internal void UpdateNativeMemoryPressure(long memoryLoadBytes, long highMemoryLoadThresholdBytes)
    {
        bool isHigh = IsHighMemoryLoad(memoryLoadBytes, highMemoryLoadThresholdBytes);
        bool wasHigh = Interlocked.Exchange(ref _highNativeMemoryPressure, isHigh ? 1 : 0) != 0;
        if (isHigh && !wasHigh)
        {
            TrimNativeBuffers();
        }
    }

#if !NETSTANDARD2_0
    private void RefreshNativeMemoryPressure()
    {
        // Sampling is demand-driven to avoid one background timer per shared pool. An idle
        // pool remains bounded by MaxRetainedNativeBuffers and trims on its next return.
        if (!_monitorNativeMemoryPressure)
        {
            return;
        }

        long now = Environment.TickCount64;
        long nextRefresh = Volatile.Read(ref _nextNativeMemoryPressureRefresh);
        if (now < nextRefresh
            || Interlocked.CompareExchange(
                ref _nextNativeMemoryPressureRefresh,
                now + NativeMemoryPressureRefreshMilliseconds,
                nextRefresh) != nextRefresh)
        {
            return;
        }

        GCMemoryInfo memoryInfo = GC.GetGCMemoryInfo();
        UpdateNativeMemoryPressure(
            memoryInfo.MemoryLoadBytes,
            memoryInfo.HighMemoryLoadThresholdBytes);
    }
#endif

    /// <summary>
    /// Rounds a native request of at most <see cref="MaxNativeBucketCapacity"/> bytes up to its
    /// bucket's power-of-two capacity, at least <see cref="MinNativeBucketCapacity"/>.
    /// </summary>
    internal static int GetNativeBucketCapacity(int minimumLength)
    {
        Debug.Assert(minimumLength <= MaxNativeBucketCapacity);
        return Math.Max(MinNativeBucketCapacity, (int)BitOperations.RoundUpToPowerOf2((uint)minimumLength));
    }

    private static int GetNativeBucketIndex(int capacity)
    {
        return BitOperations.Log2((uint)capacity) - MinNativeBucketShift;
    }

    private NativeBufferBucket GetOrCreateNativeBucket(int index)
    {
        return Volatile.Read(ref _nativeBuckets[index]) ?? CreateNativeBucket(index);
    }

    private NativeBufferBucket CreateNativeBucket(int index)
    {
        var created = new NativeBufferBucket(MaxRetainedNativeBuffers);
        return Interlocked.CompareExchange(ref _nativeBuckets[index], created, null) ?? created;
    }

    /// <summary>
    /// A bounded multi-producer, multi-consumer queue of retained native buffers of one capacity
    /// (Vyukov's array queue). Rent and return are O(1), lock-free and allocation-free: each takes
    /// one successful compare-and-swap once per large frame. The pool's retained count bounds the
    /// number of buffers, so the queue is sized to that limit rounded up to a power of two.
    /// </summary>
    private sealed class NativeBufferBucket
    {
        private readonly Slot[] _slots;
        private readonly long _mask;
        private long _enqueuePosition;
        private long _dequeuePosition;

        internal NativeBufferBucket(int capacity)
        {
            int length = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
            _slots = new Slot[length];
            _mask = length - 1;
            for (int i = 0; i < _slots.Length; i++)
            {
                _slots[i].Sequence = i;
            }
        }

        internal bool TryRent(out nint pointer)
        {
            long position = Volatile.Read(ref _dequeuePosition);
            while (true)
            {
                ref Slot slot = ref _slots[position & _mask];
                long difference = Volatile.Read(ref slot.Sequence) - (position + 1);
                if (difference == 0)
                {
                    if (Interlocked.CompareExchange(ref _dequeuePosition, position + 1, position) == position)
                    {
                        pointer = slot.Pointer;
                        slot.Pointer = 0;
                        Volatile.Write(ref slot.Sequence, position + _mask + 1);
                        return true;
                    }
                }
                else if (difference < 0)
                {
                    // Empty, or a return has claimed this slot but not yet published it.
                    pointer = 0;
                    return false;
                }

                position = Volatile.Read(ref _dequeuePosition);
            }
        }

        internal bool TryReturn(nint pointer)
        {
            long position = Volatile.Read(ref _enqueuePosition);
            while (true)
            {
                ref Slot slot = ref _slots[position & _mask];
                long difference = Volatile.Read(ref slot.Sequence) - position;
                if (difference == 0)
                {
                    if (Interlocked.CompareExchange(ref _enqueuePosition, position + 1, position) == position)
                    {
                        slot.Pointer = pointer;
                        Volatile.Write(ref slot.Sequence, position + 1);
                        return true;
                    }
                }
                else if (difference < 0)
                {
                    // Full, or a rent has claimed this slot but not yet released it.
                    return false;
                }

                position = Volatile.Read(ref _enqueuePosition);
            }
        }

        private struct Slot
        {
            public long Sequence;
            public nint Pointer;
        }

        internal int Trim()
        {
            int released = 0;
            while (TryRent(out nint pointer))
            {
                Marshal.FreeHGlobal(pointer);
                released++;
            }

            return released;
        }
    }
}

/// <summary>
/// Contiguous pooled response storage outside the managed large object heap. Ownership
/// follows the same explicit transfer and disposal path as managed pooled responses.
/// </summary>
internal sealed unsafe class NativeResponseBuffer : MemoryManager<byte>
{
    private static readonly Reservoir.ObjectPool<NativeResponseBuffer, WrapperPoolPolicy> s_pool =
        new(new WrapperPoolPolicy(), 256);

    private ResponseBufferPool? _pool;
    private IntPtr _pointer;
    private int _capacity;
    private int _disposed = 1;

    private NativeResponseBuffer()
    {
    }

    internal IntPtr Address => _pointer;

    internal static NativeResponseBuffer Rent(ResponseBufferPool pool, IntPtr pointer, int capacity)
    {
        NativeResponseBuffer buffer = s_pool.Rent();
        buffer._pool = pool;
        buffer._pointer = pointer;
        buffer._capacity = capacity;
        Volatile.Write(ref buffer._disposed, 0);
        return buffer;
    }

    public override Span<byte> GetSpan()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new Span<byte>((void*)_pointer, _capacity);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)elementIndex, (uint)_capacity);
        return new MemoryHandle((byte*)_pointer + elementIndex, default, this);
    }

    public override void Unpin()
    {
    }

    internal void Return()
    {
        Dispose(disposing: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ResponseBufferPool pool = _pool!;
        nint pointer = _pointer;
        int capacity = _capacity;
        _pool = null;
        _pointer = IntPtr.Zero;
        _capacity = 0;
        pool.ReturnNative(pointer, capacity);
        s_pool.Return(this);
    }

    // Like PooledResponseMemory, this fixed-capacity wrapper pool needs no retained-count
    // diagnostics or capacity ratcheting, so it uses Reservoir directly.
    private readonly struct WrapperPoolPolicy
        : Reservoir.IPooledObjectPolicy<NativeResponseBuffer>, Reservoir.INonThrowingResetPolicy
    {
        public NativeResponseBuffer Create()
        {
            return new();
        }

        public void Destroy(NativeResponseBuffer item)
        {
        }

        public bool TryReset(NativeResponseBuffer item)
        {
            return true;
        }
    }
}

internal readonly struct PooledResponseBuffer : IDisposable
{
    private readonly byte[]? _buffer;
    private readonly NativeResponseBuffer? _nativeBuffer;
    private readonly int _offset;
    private readonly ResponseBufferPool? _pool;

    public PooledResponseBuffer(
        byte[] buffer,
        int length,
        bool isPooled,
        int offset = 0,
        ResponseBufferPool? pool = null)
    {
        _buffer = buffer;
        _nativeBuffer = null;
        Length = length;
        IsPooled = isPooled;
        _offset = offset;
        _pool = pool;
    }

    internal PooledResponseBuffer(
        NativeResponseBuffer buffer,
        int length,
        int offset = 0)
    {
        _buffer = null;
        _nativeBuffer = buffer;
        Length = length;
        IsPooled = true;
        _offset = offset;
        _pool = null;
    }

    public byte[] Buffer => _buffer ?? throw new InvalidOperationException("Response uses native memory.");
    public int Length
    {
        get;
    }
    public bool IsPooled
    {
        get;
    }
    internal bool UsesNativeMemory => _nativeBuffer is not null;

    public ReadOnlyMemory<byte> Data => _nativeBuffer is not null
        ? _nativeBuffer.Memory.Slice(_offset, Length)
        : _buffer.AsMemory(_offset, Length);

    /// <summary>
    /// Creates a new view of the buffer with an adjusted offset.
    /// Ownership is transferred - the caller should not dispose the original buffer.
    /// </summary>
    public PooledResponseBuffer Slice(int additionalOffset)
    {
        return _nativeBuffer is not null
            ? new PooledResponseBuffer(
                _nativeBuffer,
                Length - additionalOffset,
                _offset + additionalOffset)
            : new PooledResponseBuffer(
                _buffer!,
                Length - additionalOffset,
                IsPooled,
                _offset + additionalOffset,
                _pool);
    }

    /// <summary>
    /// Transfers ownership of this buffer to a new PooledResponseMemory instance.
    /// After calling this, the buffer should NOT be disposed via this struct.
    /// </summary>
    public PooledResponseMemory TransferOwnership(
        IResponseMemoryReservation? reservation = null)
    {
        return _nativeBuffer is not null
            ? PooledResponseMemory.Create(_nativeBuffer, Length, _offset, reservation)
            : PooledResponseMemory.Create(_buffer!, Length, IsPooled, _offset, _pool, reservation);
    }

    public void Dispose()
    {
        if (_nativeBuffer is not null)
        {
            _nativeBuffer.Return();
        }
        else if (IsPooled && _buffer is not null)
        {
            Debug.Assert(_pool is not null, "Pooled buffer must have a non-null pool reference");
            _pool!.Pool.Return(_buffer);
        }
    }
}

/// <summary>
/// A class-based wrapper for pooled response memory that implements IPooledMemory.
/// Used to transfer buffer ownership from KafkaConnection to FetchResponse/RecordBatch
/// for zero-copy record parsing.
/// </summary>
internal sealed class PooledResponseMemory : IPooledMemory
{
    // This private fixed-capacity pool needs neither retained-count diagnostics nor
    // capacity ratcheting, so it uses Reservoir directly.
    private static readonly Reservoir.ObjectPool<PooledResponseMemory, MemoryPoolPolicy> s_pool =
        new(new MemoryPoolPolicy(), 256);

    private byte[]? _buffer;
    private NativeResponseBuffer? _nativeBuffer;
    private int _length;
    private bool _isPooled;
    private int _offset;
    private ResponseBufferPool? _pool;
    private IResponseMemoryReservation? _reservation;
    private int _pooled;
    private int _disposed = 1;

    private PooledResponseMemory()
    {
    }

    internal static PooledResponseMemory Create(
        byte[] buffer,
        int length,
        bool isPooled,
        int offset,
        ResponseBufferPool? pool = null,
        IResponseMemoryReservation? reservation = null)
    {
        PooledResponseMemory memory = s_pool.Rent();
        memory.Initialize(buffer, length, isPooled, offset, pool, reservation, pooled: true);
        return memory;
    }

    internal static PooledResponseMemory Create(
        NativeResponseBuffer buffer,
        int length,
        int offset,
        IResponseMemoryReservation? reservation = null)
    {
        PooledResponseMemory memory = s_pool.Rent();
        memory._buffer = null;
        memory._nativeBuffer = buffer;
        memory._length = length;
        memory._isPooled = true;
        memory._offset = offset;
        memory._pool = null;
        memory._reservation = reservation;
        memory._pooled = 1;
        Volatile.Write(ref memory._disposed, 0);
        return memory;
    }

    private void Initialize(
        byte[] buffer,
        int length,
        bool isPooled,
        int offset,
        ResponseBufferPool? pool,
        IResponseMemoryReservation? reservation,
        bool pooled)
    {
        _buffer = buffer;
        _nativeBuffer = null;
        _length = length;
        _isPooled = isPooled;
        _offset = offset;
        _pool = pool;
        _reservation = reservation;
        _pooled = pooled ? 1 : 0;
        Volatile.Write(ref _disposed, 0);
    }

    public ReadOnlyMemory<byte> Memory => _nativeBuffer is not null
        ? _nativeBuffer.Memory.Slice(_offset, _length)
        : _buffer is not null
            ? _buffer.AsMemory(_offset, _length)
            : throw new ObjectDisposedException(nameof(PooledResponseMemory));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // The disposal claim above grants exclusive access until this owner returns
        // to the pool. Clearing each field needs no additional atomic operation.
        byte[]? buffer = _buffer;
        NativeResponseBuffer? nativeBuffer = _nativeBuffer;
        IResponseMemoryReservation? reservation = _reservation;
        _buffer = null;
        _nativeBuffer = null;
        _reservation = null;
        try
        {
            nativeBuffer?.Return();
            if (_isPooled && buffer is not null)
            {
                Debug.Assert(_pool is not null, "Pooled buffer must have a non-null pool reference");
                _pool!.Pool.Return(buffer);
            }
        }
        finally
        {
            reservation?.Dispose();
        }

        if (Volatile.Read(ref _pooled) != 0)
        {
            s_pool.Return(this);
        }
    }

    private readonly struct MemoryPoolPolicy
        : Reservoir.IPooledObjectPolicy<PooledResponseMemory>, Reservoir.INonThrowingResetPolicy
    {
        public PooledResponseMemory Create()
        {
            return new();
        }

        public void Destroy(PooledResponseMemory item)
        {
        }

        public bool TryReset(PooledResponseMemory item)
        {
            item._buffer = null;
            item._nativeBuffer = null;
            item._length = 0;
            item._isPooled = false;
            item._offset = 0;
            item._pool = null;
            item._reservation = null;
            item._pooled = 0;
            Volatile.Write(ref item._disposed, 1);
            return true;
        }
    }
}

/// <summary>
/// Thread-safe bounded pool for <see cref="PooledPendingRequest"/> instances.
/// Uses Reservoir's bounded, preallocated storage for zero-allocation rent and return.
/// </summary>
internal sealed class PendingRequestPool
{
    private const int DefaultMaxPoolSize = 256;
    private readonly Reservoir.ObjectPool<PooledPendingRequest, PoolPolicy> _pool;
    private int _poolCount;

    public PendingRequestPool() : this(DefaultMaxPoolSize) { }

    public PendingRequestPool(int maxPoolSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPoolSize);
        _pool = new Reservoir.ObjectPool<PooledPendingRequest, PoolPolicy>(
            new PoolPolicy(this),
            maxPoolSize);
    }

    public int ApproximateCount => Volatile.Read(ref _poolCount);

    /// <summary>
    /// Gets a <see cref="PooledPendingRequest"/> from the pool, or creates a new one if empty.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PooledPendingRequest Rent()
    {
        PooledPendingRequest request = _pool.Rent();
        Interlocked.Decrement(ref _poolCount);
        return request;
    }

    /// <summary>
    /// Returns a <see cref="PooledPendingRequest"/> to the pool for reuse.
    /// If the pool is full, the instance is discarded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return(PooledPendingRequest request)
    {
        _pool.Return(request);
    }

    private readonly struct PoolPolicy(PendingRequestPool owner)
        : Reservoir.IPooledObjectDestroyPolicy<PooledPendingRequest>
    {
        public PooledPendingRequest Create()
        {
            Interlocked.Increment(ref owner._poolCount);
            return new PooledPendingRequest();
        }

        public bool TryReset(PooledPendingRequest request)
        {
            // Destroy balances this increment if reset throws or retention is rejected.
            Interlocked.Increment(ref owner._poolCount);
            request.Reset();
            return true;
        }

        public void Destroy(PooledPendingRequest request)
        {
            Interlocked.Decrement(ref owner._poolCount);
        }
    }
}

/// <summary>
/// A poolable pending request that implements <see cref="IValueTaskSource{T}"/> for zero-allocation
/// async completion. Uses <see cref="ManualResetValueTaskSourceCore{T}"/> internally.
/// </summary>
internal sealed class PooledPendingRequest : IValueTaskSource<PooledResponseBuffer>
{
    /// <summary>
    /// Maximum reasonable number of tagged fields in a Kafka response header.
    /// Values exceeding this threshold indicate data corruption or protocol misalignment.
    /// </summary>
    private const int MaxReasonableTagCount = 1000;

    private const int StatePending = 0;
    private const int StateCompleting = 1;
    private const int StateCompleted = 2;

    private const int AdmissionIdle = 0;
    private const int AdmissionWaiting = 1;
    private const int AdmissionTimeoutDeferred = 2;

    private const int InPlaceResponseReady = 1;

    private const long PendingKeyRegistered = 1;

    private ManualResetValueTaskSourceCore<PooledResponseBuffer> _core = new() { RunContinuationsAsynchronously = true };
    private short _responseHeaderVersion;
    private CancellationTokenRegistration _cancellationRegistration;
    private CancellationToken _cancellationToken;
    // Stopwatch timestamp at which the connection's timeout timer expires this request, or 0
    // when the request has no connection-owned deadline (the caller's token is the timeout).
    // Written by the request owner before the timer can read it; consumed by value
    // (TryConsumeDeadline) once the timer has expired it.
    private long _deadlineTimestamp;
    // While registered in a connection's pending-request table: the correlation ID (high 32
    // bits), the core version it was registered with (bits 16-31) and PendingKeyRegistered.
    // 0 otherwise. Readers validate a slot's request against it, and removal claims it with
    // one CAS, so exactly one remover owns returning the request to its pool.
    private long _pendingKey;
    // Set before the timeout is published, read by the awaiter after the await throws.
    private bool _timedOut;
    // When the request's frame write started, or 0 when no listener records request durations.
    // Written before the first socket call that carries the frame, so before any response to it.
    private long _writeStartedTimestamp;
    // Time from that write to the complete response, or -1. Set before the response is published.
    private long _responseElapsedTicks = -1;
    private KafkaConnection? _admissionConnection;
    private int _admissionState; // High 16 bits = core version; low 16 bits = Admission*
    private bool _checkCrcs;
    private int _maxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes;
    private IResponseMemoryPool? _responseMemoryPool;
    private IResponseMemoryReservation? _responseMemoryReservation;
    private int _state; // High 16 bits = core version; low 16 bits = State*
    // High 16 bits = core version; low 16 bits = InPlaceResponseReady once an inline
    // continuation that parses without keeping the buffer is registered. 0 otherwise.
    private int _inPlaceResponseState;

    /// <summary>
    /// Initializes the request for a new operation.
    /// </summary>
    public void Initialize(
        short responseHeaderVersion,
        CancellationToken cancellationToken,
        bool registerCancellation = true,
        bool checkCrcs = false,
        bool runContinuationsAsynchronously = true,
        int maxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes,
        IResponseMemoryPool? responseMemoryPool = null,
        KafkaConnection? admissionConnection = null)
    {
        _admissionConnection = admissionConnection;
        _responseHeaderVersion = responseHeaderVersion;
        _cancellationToken = cancellationToken;
        _deadlineTimestamp = 0;
        _timedOut = false;
        _writeStartedTimestamp = 0;
        _responseElapsedTicks = -1;
        _checkCrcs = checkCrcs;
        _maxDecompressedBatchBytes = maxDecompressedBatchBytes;
        _responseMemoryPool = responseMemoryPool;
        _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;
        _state = CreateState(_core.Version, StatePending);
        _admissionState = CreateState(_core.Version, AdmissionIdle);
        _inPlaceResponseState = 0;

        // Register for cancellation if the token can be cancelled. The callback only
        // completes this request, so it does not need the caller's ExecutionContext.
        if (registerCancellation && cancellationToken.CanBeCanceled)
        {
            _cancellationRegistration = cancellationToken.UnsafeRegister(
                static state => ((PooledPendingRequest)state!).OnCancelled(),
                this);
        }
    }

    /// <summary>
    /// Registers an additional cancellation token (e.g., for timeout).
    /// Replaces any existing registration.
    /// </summary>
    public void RegisterCancellation(CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        CancellationTokenRegistration newRegistration = cancellationToken.CanBeCanceled
            ? cancellationToken.UnsafeRegister(
                static state => ((PooledPendingRequest)state!).OnCancelled(),
                this)
            : default;

        CancellationTokenRegistration oldRegistration = _cancellationRegistration;
        _cancellationRegistration = newRegistration;
        oldRegistration.Dispose();
    }

    /// <summary>
    /// Arms a connection-owned request timeout: the connection's timeout timer expires this
    /// request at <paramref name="deadlineTimestamp"/> (see <see cref="OnDeadlineExpired"/>),
    /// and <paramref name="callerCancellationToken"/> cancels it directly. While the connection
    /// waits for response-memory admission the timeout is deferred; caller cancellation is not.
    /// A <paramref name="deadlineTimestamp"/> of 0 arms no timeout.
    /// </summary>
    public void ArmDeadline(long deadlineTimestamp, CancellationToken callerCancellationToken)
    {
        RegisterCancellation(callerCancellationToken);
        Volatile.Write(ref _deadlineTimestamp, deadlineTimestamp);
    }

    /// <summary>
    /// The connection-owned deadline, or 0 when none is armed or the timer consumed it.
    /// </summary>
    internal long DeadlineTimestamp => Volatile.Read(ref _deadlineTimestamp);

    /// <summary>
    /// Consumes <paramref name="observedDeadline"/> so the connection's timer does not expire
    /// this request again (a deferred timeout stays consumed). Compares by value, so a deadline
    /// armed by a later registration of this pooled instance is left alone.
    /// </summary>
    internal bool TryConsumeDeadline(long observedDeadline)
    {
        return Interlocked.CompareExchange(ref _deadlineTimestamp, 0, observedDeadline) == observedDeadline;
    }

    /// <summary>
    /// The registration key, or 0 when the request is not in a pending-request table.
    /// </summary>
    internal long PendingKey => Volatile.Read(ref _pendingKey);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsRegisteredKey(long key)
    {
        return (key & PendingKeyRegistered) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static short GetPendingKeyVersion(long key)
    {
        return unchecked((short)(key >> 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsKeyFor(long key, int correlationId)
    {
        return IsRegisteredKey(key) && (int)(key >> 32) == correlationId;
    }

    /// <summary>
    /// Records the registration under <paramref name="correlationId"/> for the current version.
    /// Written before the connection publishes the request in its table.
    /// </summary>
    internal void SetPendingKey(int correlationId)
    {
        long key = ((long)correlationId << 32) | ((long)(ushort)_core.Version << 16) | PendingKeyRegistered;
        Volatile.Write(ref _pendingKey, key);
    }

    /// <summary>
    /// Clears a key whose registration never published (its table slot was taken).
    /// </summary>
    internal void ClearPendingKey()
    {
        Volatile.Write(ref _pendingKey, 0);
    }

    /// <summary>
    /// True while this request is registered under <paramref name="correlationId"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsPendingAs(int correlationId)
    {
        return IsKeyFor(Volatile.Read(ref _pendingKey), correlationId);
    }

    /// <summary>
    /// Gets the version this request was registered with under <paramref name="correlationId"/>.
    /// The key is read once, so the correlation ID and version belong to one registration.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetPendingVersion(int correlationId, out short version)
    {
        long key = Volatile.Read(ref _pendingKey);
        version = GetPendingKeyVersion(key);
        return IsKeyFor(key, correlationId);
    }

    /// <summary>
    /// Gets the version of the current registration, whatever its correlation ID.
    /// </summary>
    internal bool TryGetPendingVersion(out short version)
    {
        long key = Volatile.Read(ref _pendingKey);
        version = GetPendingKeyVersion(key);
        return IsRegisteredKey(key);
    }

    /// <summary>
    /// Ends the registration under <paramref name="correlationId"/>. Returns true for exactly
    /// one caller per registration.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReleasePendingKey(int correlationId, out short version)
    {
        long key = Volatile.Read(ref _pendingKey);
        version = GetPendingKeyVersion(key);
        return IsKeyFor(key, correlationId)
            && Interlocked.CompareExchange(ref _pendingKey, 0, key) == key;
    }

    /// <summary>
    /// True when the connection-owned deadline, not the caller or the connection, ended this
    /// request. Read by the awaiter after the request completed.
    /// </summary>
    public bool TimedOut => _timedOut;

    /// <summary>
    /// Stopwatch ticks from writing the request to receiving its whole response, or -1 when that
    /// was not measured. Read by the awaiter after the request completed.
    /// </summary>
    internal long ResponseElapsedTicks => _responseElapsedTicks;

    /// <summary>
    /// Starts the request duration when a listener records it. Called before the request's frame
    /// reaches the socket, by a writer that still owns this request.
    /// </summary>
    internal void MarkWriteStarted()
    {
        if (BrokerMetrics.RequestDuration.Enabled)
        {
            Volatile.Write(ref _writeStartedTimestamp, Stopwatch.GetTimestamp());
        }
    }

    /// <summary>
    /// Disposes the current cancellation registration without full reset.
    /// </summary>
    public void DisposeRegistration()
    {
        _cancellationRegistration.Dispose();
        _cancellationRegistration = default;
        Volatile.Write(ref _deadlineTimestamp, 0);
    }

    private void OnCancelled()
    {
        TrySetCanceled(_cancellationToken);
    }

    /// <summary>
    /// Expires the captured request version when its connection-owned deadline passed, unless
    /// the connection is waiting for response-memory admission: that wait is local backpressure,
    /// so the timeout is deferred and the connection receive timeout bounds what follows.
    /// </summary>
    internal void OnDeadlineExpired(short expectedVersion)
    {
        if (TryDeferTimeoutForAdmission(expectedVersion) || !TryClaimCompletion(expectedVersion))
        {
            return;
        }

        _timedOut = true;
        // Mark as completed before publishing completion; a continuation may
        // return this instance to the pool afterwards.
        Volatile.Write(ref _state, CreateState(expectedVersion, StateCompleted));
        _core.SetException(new OperationCanceledException());
    }

    /// <summary>
    /// Marks the captured request version as blocked by response-memory admission on its
    /// connection. The wait is local backpressure, so the request timeout must not fail it.
    /// Called by the receive loop for the admitted frame, or by a queued request's timeout.
    /// </summary>
    internal bool TryBeginAdmissionWait(short expectedVersion)
    {
        return Interlocked.CompareExchange(
            ref _admissionState,
            CreateState(expectedVersion, AdmissionWaiting),
            CreateState(expectedVersion, AdmissionIdle)) == CreateState(expectedVersion, AdmissionIdle);
    }

    /// <summary>
    /// Ends an admission wait. A timeout deferred during the wait stays consumed: the frame
    /// is admitted and its body is bounded by the connection receive timeout from here on.
    /// </summary>
    internal void EndAdmissionWait(short expectedVersion)
    {
        Interlocked.CompareExchange(
            ref _admissionState,
            CreateState(expectedVersion, AdmissionIdle),
            CreateState(expectedVersion, AdmissionWaiting));
    }

    private bool TryDeferTimeoutForAdmission(short version)
    {
        // Every response on this TCP stream is blocked by the same admission wait, including
        // requests sent after the wait began. Check only on timeout, not on frame dispatch.
        // Once deferred, the connection receive watchdog bounds broker silence after admission.
        if (_admissionConnection?.IsResponseAdmissionWaiting == true)
        {
            TryBeginAdmissionWait(version);
        }

        // The caller's registration stays active through a deferred timeout, so caller
        // cancellation still reaches this request while admission waits.
        return !_cancellationToken.IsCancellationRequested
            && Interlocked.CompareExchange(
                ref _admissionState,
                CreateState(version, AdmissionTimeoutDeferred),
                CreateState(version, AdmissionWaiting)) == CreateState(version, AdmissionWaiting);
    }

    /// <summary>
    /// Gets a <see cref="ValueTask{T}"/> bound to this source.
    /// </summary>
    public ValueTask<PooledResponseBuffer> AsValueTask()
    {
        return new(this, _core.Version);
    }

    /// <summary>
    /// Gets the current version token.
    /// </summary>
    public short Version => _core.Version;

    public bool CheckCrcs => _checkCrcs;

    public int MaxDecompressedBatchBytes => _maxDecompressedBatchBytes;

    public bool TryGetResponseMemoryPool(
        short expectedVersion,
        out IResponseMemoryPool? responseMemoryPool)
    {
        int pendingState = CreateState(expectedVersion, StatePending);
        if (Volatile.Read(ref _state) != pendingState)
        {
            responseMemoryPool = null;
            return false;
        }

        // A cancellation can complete, remove and reset this request between the state check
        // and the pool read, and Reset clears the pool. Re-check the state after the pool read:
        // a completed request leaves pendingState (full fence) before Reset clears the pool, so
        // its null pool read fails this check. A request removed without completion (send-failure
        // cleanup) keeps pendingState until Reset, so callers also re-check the registration.
        responseMemoryPool = Volatile.Read(ref _responseMemoryPool);
        if (Volatile.Read(ref _state) != pendingState)
        {
            responseMemoryPool = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Registers an internal continuation without capturing a scheduling or execution context.
    /// With <see cref="Initialize"/>'s <c>runContinuationsAsynchronously: false</c>, completion
    /// then runs the continuation synchronously. When <paramref name="parsesResponseInPlace"/> is
    /// true, the continuation must finish with the response buffer before it returns, and
    /// <see cref="CanParseResponseInPlace"/> reports true from the moment it is registered.
    /// </summary>
    internal void OnCompletedInline(Action<object?> continuation, object state, bool parsesResponseInPlace)
    {
        short version = _core.Version;
        bool inPlace = parsesResponseInPlace && !_core.RunContinuationsAsynchronously;
        _core.OnCompleted(continuation, state, version, ValueTaskSourceOnCompletedFlags.None);

        // Publish only after the continuation is registered: a completion that observes this
        // flag also observes the registration and runs the continuation inside TryComplete.
        // A completion that wins the race sees no flag and copies the response.
        if (inPlace)
        {
            Volatile.Write(ref _inPlaceResponseState, CreateState(version, InPlaceResponseReady));
        }
    }

    /// <summary>
    /// True when completing this request version runs a registered continuation synchronously
    /// that releases the response buffer before <see cref="TryComplete(short, PooledResponseBuffer, IResponseMemoryReservation?)"/>
    /// returns, so a transient view over a receive buffer can be passed instead of a copy.
    /// </summary>
    internal bool CanParseResponseInPlace(short expectedVersion)
    {
        return Volatile.Read(ref _inPlaceResponseState) == CreateState(expectedVersion, InPlaceResponseReady);
    }

    public IResponseMemoryReservation? TakeResponseMemoryReservation()
    {
        return Interlocked.Exchange(ref _responseMemoryReservation, null);
    }

    /// <summary>
    /// Attempts to complete the request with response data.
    /// Returns false if already completed (cancelled or failed).
    /// </summary>
    public bool TryComplete(PooledResponseBuffer pooledBuffer)
    {
        return TryComplete(_core.Version, pooledBuffer, reservation: null);
    }

    /// <summary>
    /// Attempts to complete the request with response data for the captured version.
    /// Returns false if the request was already completed or reused.
    /// </summary>
    public bool TryComplete(short expectedVersion, PooledResponseBuffer pooledBuffer)
    {
        return TryComplete(expectedVersion, pooledBuffer, reservation: null);
    }

    internal bool TryComplete(
        short expectedVersion,
        PooledResponseBuffer pooledBuffer,
        IResponseMemoryReservation? reservation)
    {
        // Atomically claim the completing state
        if (!TryClaimCompletion(expectedVersion))
        {
            return false; // Already completing or completed
        }

        // CRITICAL: Parse the response BEFORE setting state to completed.
        // SetResult/SetException invokes the continuation synchronously, which may
        // return this request to the pool. We must not access any mutable state after
        // calling SetResult/SetException.
        PooledResponseBuffer result = default;
        Exception? parseException = null;
        _responseMemoryReservation = reservation;
        long writeStarted = Volatile.Read(ref _writeStartedTimestamp);
        if (writeStarted != 0)
        {
            _responseElapsedTicks = Stopwatch.GetTimestamp() - writeStarted;
        }

        try
        {
            result = ParseAndSliceResponse(pooledBuffer);
        }
        catch (Exception ex)
        {
            pooledBuffer.Dispose();
            Interlocked.Exchange(ref _responseMemoryReservation, null)?.Dispose();
            parseException = ex;
        }

        // Mark as completed BEFORE invoking continuation.
        // The continuation may return this instance to the pool, and we must not
        // access mutable state after that point.
        Volatile.Write(ref _state, CreateState(expectedVersion, StateCompleted));

        // Publish the completion after all mutable request state has been read.
        if (parseException is not null)
        {
            _core.SetException(parseException);
        }
        else
        {
            _core.SetResult(result);
        }

        return true;
    }

    /// <summary>
    /// Attempts to complete the request with an exception.
    /// Returns false if already completed.
    /// </summary>
    public bool TrySetException(Exception exception)
    {
        return TrySetException(_core.Version, exception);
    }

    /// <summary>
    /// Attempts to complete the captured request version with an exception.
    /// Returns false if already completed or reused.
    /// </summary>
    public bool TrySetException(short expectedVersion, Exception exception)
    {
        if (!TryClaimCompletion(expectedVersion))
        {
            return false;
        }

        // Mark as completed before publishing completion; a continuation may
        // return this instance to the pool afterwards.
        Volatile.Write(ref _state, CreateState(expectedVersion, StateCompleted));
        _core.SetException(exception);
        return true;
    }

    /// <summary>
    /// Attempts to cancel the request.
    /// Returns false if already completed.
    /// </summary>
    public bool TrySetCanceled()
    {
        return TrySetCanceled(_cancellationToken);
    }

    /// <summary>
    /// Attempts to cancel the request with the token that triggered cancellation.
    /// Returns false if already completed.
    /// </summary>
    public bool TrySetCanceled(CancellationToken cancellationToken)
    {
        short version = _core.Version;
        if (!TryClaimCompletion(version))
        {
            return false;
        }

        // Mark as completed before publishing completion; a continuation may
        // return this instance to the pool afterwards.
        Volatile.Write(ref _state, CreateState(version, StateCompleted));
        _core.SetException(new OperationCanceledException(cancellationToken));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryClaimCompletion(short expectedVersion)
    {
        int pendingState = CreateState(expectedVersion, StatePending);
        int completingState = CreateState(expectedVersion, StateCompleting);
        return Interlocked.CompareExchange(ref _state, completingState, pendingState) == pendingState;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CreateState(short version, int state)
    {
        return ((ushort)version << 16) | state;
    }

    private PooledResponseBuffer ParseAndSliceResponse(PooledResponseBuffer pooledBuffer)
    {
        // Skip the response header (correlation ID already read, skip tagged fields if flexible)
        int offset = 4; // Correlation ID already parsed
        int bufferLength = pooledBuffer.Length;

        // Bounds check: ensure we have at least the correlation ID
        if (offset > bufferLength)
        {
            throw new InvalidOperationException(
                $"Response buffer too small for correlation ID: buffer length {bufferLength}, required offset {offset}");
        }

        if (_responseHeaderVersion >= 1)
        {
            // Skip tagged fields - read varint count and skip
            if (offset >= bufferLength)
            {
                throw new InvalidOperationException(
                    $"Response buffer truncated before tagged field count: offset {offset}, buffer length {bufferLength}");
            }

            ReadOnlySpan<byte> span = pooledBuffer.Data.Span[offset..];
            if (span[0] == 0)
            {
                // Almost every response header has no tagged fields: a single zero count byte.
                return pooledBuffer.Slice(offset + 1);
            }

            (int tagCount, int bytesRead, bool tagCountSuccess) = ConnectionHelper.ReadUnsignedVarInt(span);
            if (!tagCountSuccess)
            {
                throw new InvalidOperationException(
                    $"Incomplete or malformed VarInt for tagged field count at offset {offset} (buffer length: {bufferLength})");
            }

            offset += bytesRead;

            // Sanity check: tag count should be reasonable
            if (tagCount > MaxReasonableTagCount)
            {
                throw new InvalidOperationException(
                    $"Unreasonable tagged field count {tagCount} at offset {offset - bytesRead} (buffer length: {bufferLength}). Possible data corruption.");
            }

            for (int i = 0; i < tagCount; i++)
            {
                if (offset >= bufferLength)
                {
                    throw new InvalidOperationException(
                        $"Response buffer truncated while reading tag key at offset {offset} (buffer length: {bufferLength}, tag index: {i}/{tagCount})");
                }

                span = pooledBuffer.Data.Span[offset..];
                (_, int tagBytesRead, bool tagKeySuccess) = ConnectionHelper.ReadUnsignedVarInt(span);
                if (!tagKeySuccess)
                {
                    throw new InvalidOperationException(
                        $"Incomplete or malformed VarInt for tag key at offset {offset} (buffer length: {bufferLength}, tag index: {i}/{tagCount})");
                }

                offset += tagBytesRead;

                if (offset >= bufferLength)
                {
                    throw new InvalidOperationException(
                        $"Response buffer truncated while reading tag size at offset {offset} (buffer length: {bufferLength}, tag index: {i}/{tagCount})");
                }

                span = pooledBuffer.Data.Span[offset..];
                (int size, int sizeBytesRead, bool tagSizeSuccess) = ConnectionHelper.ReadUnsignedVarInt(span);
                if (!tagSizeSuccess)
                {
                    throw new InvalidOperationException(
                        $"Incomplete or malformed VarInt for tag size at offset {offset} (buffer length: {bufferLength}, tag index: {i}/{tagCount})");
                }

                offset += sizeBytesRead + size;

                if (offset > bufferLength)
                {
                    throw new InvalidOperationException(
                        $"Tag data extends beyond buffer: offset {offset} after reading tag size {size} (buffer length: {bufferLength}, tag index: {i}/{tagCount})");
                }
            }
        }

        // Final bounds check
        if (offset > bufferLength)
        {
            throw new InvalidOperationException(
                $"Response header parsing exceeded buffer: final offset {offset}, buffer length {bufferLength}");
        }

        return pooledBuffer.Slice(offset);
    }

    /// <summary>
    /// Resets the request for reuse. Called when returning to pool.
    /// </summary>
    public void Reset()
    {
        // Dispose cancellation registration
        _cancellationRegistration.Dispose();
        _cancellationRegistration = default;
        _cancellationToken = default;
        _deadlineTimestamp = 0;
        _timedOut = false;
        _admissionConnection = null;
        _checkCrcs = false;
        _maxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes;
        _responseMemoryPool = null;
        Interlocked.Exchange(ref _responseMemoryReservation, null)?.Dispose();
        _inPlaceResponseState = 0;

        // Reset the core for reuse
        _core.Reset();
        _state = CreateState(_core.Version, StatePending);
    }

    // IValueTaskSource implementation
    PooledResponseBuffer IValueTaskSource<PooledResponseBuffer>.GetResult(short token)
    {
        return _core.GetResult(token);
    }

    ValueTaskSourceStatus IValueTaskSource<PooledResponseBuffer>.GetStatus(short token)
    {
        return _core.GetStatus(token);
    }

    void IValueTaskSource<PooledResponseBuffer>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        _core.OnCompleted(continuation, state, token, flags);
    }
}
