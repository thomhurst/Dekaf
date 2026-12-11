using System.Diagnostics;
using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using CompressionType = Dekaf.Protocol.Records.CompressionType;

namespace Dekaf.Telemetry;

internal sealed record ClientTelemetrySubscription(
    Guid ClientInstanceId,
    int SubscriptionId,
    sbyte CompressionType,
    int PushIntervalMs,
    int TelemetryMaxBytes,
    bool DeltaTemporality,
    IReadOnlyList<string> RequestedMetrics);

internal interface IClientTelemetryPayloadProvider
{
    ReadOnlyMemory<byte> Collect(
        ClientTelemetrySubscription subscription,
        ClientTelemetryMetricSnapshot metrics,
        bool terminating);
}

internal sealed class EmptyClientTelemetryPayloadProvider : IClientTelemetryPayloadProvider
{
    public static EmptyClientTelemetryPayloadProvider Instance
    {
        get;
    } = new();

    public ReadOnlyMemory<byte> Collect(
        ClientTelemetrySubscription subscription,
        ClientTelemetryMetricSnapshot metrics,
        bool terminating)
    {
        return ReadOnlyMemory<byte>.Empty;
    }
}

internal sealed partial class ClientTelemetryManager : IAsyncDisposable
{
    private static readonly TimeSpan s_defaultStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_defaultSubscriptionRetryBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_defaultSubscriptionRetryMaxBackoff = TimeSpan.FromSeconds(30);

    private readonly IConnectionPool _connectionPool;
    private readonly MetadataManager _metadataManager;
    private readonly ClientTelemetryMetricCollector? _metricCollector;
    private readonly CompressionCodecRegistry _compressionCodecs;
    private readonly IClientTelemetryPayloadProvider _payloadProvider;
    private readonly ILogger<ClientTelemetryManager> _logger;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly TaskCompletionSource<bool> _stopCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private ClientTelemetrySubscription? _subscription;
    private int _started;
    private int _stopRequested;
    private int _stopped;
    private int _disabled;
    private int _disposed;

    public ClientTelemetryManager(
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        ILogger<ClientTelemetryManager>? logger = null,
        ClientTelemetryMetricCollector? metricCollector = null,
        CompressionCodecRegistry? compressionCodecs = null,
        IClientTelemetryPayloadProvider? payloadProvider = null,
        bool enabled = true)
    {
        _connectionPool = connectionPool;
        _metadataManager = metadataManager;
        _metricCollector = metricCollector;
        _compressionCodecs = compressionCodecs ?? CompressionCodecRegistry.Default;
        _logger = logger ?? NullLogger<ClientTelemetryManager>.Instance;
        _payloadProvider = payloadProvider ?? new ClientTelemetryPayloadProvider(_compressionCodecs);
        if (!enabled)
        {
            // Metrics push is off (enable.metrics.push=false): never request a subscription or push,
            // and stop recording metrics that no push would read.
            _disabled = 1;
            _metricCollector?.Disable();
        }
    }

    internal Guid? ClientInstanceId => Volatile.Read(ref _subscription)?.ClientInstanceId;
    internal int SubscriptionId => Volatile.Read(ref _subscription)?.SubscriptionId ?? -1;
    internal bool IsDisabled => Volatile.Read(ref _disabled) != 0;
    internal bool IsStarted => Volatile.Read(ref _started) != 0;

    // A subscription request that fails transiently (no broker in metadata yet, a connection
    // reset, a retriable error code) is retried by the loop with exponential backoff, so a broker
    // restarting while the client starts does not leave telemetry off for the client's lifetime.
    internal TimeSpan SubscriptionRetryBackoff
    {
        get; init;
    } = s_defaultSubscriptionRetryBackoff;
    internal TimeSpan SubscriptionRetryMaxBackoff
    {
        get; init;
    } = s_defaultSubscriptionRetryMaxBackoff;

    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _stopRequested) != 0 ||
            Volatile.Read(ref _started) != 0 ||
            Volatile.Read(ref _disabled) != 0)
        {
            return;
        }

        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                Volatile.Read(ref _stopRequested) != 0 ||
                Volatile.Read(ref _started) != 0 ||
                Volatile.Read(ref _disabled) != 0)
            {
                return;
            }

            // A null subscription that did not disable telemetry is transient: the loop starts anyway
            // and keeps requesting one with backoff.
            using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            ClientTelemetrySubscription? subscription = await TryFetchSubscriptionAsync(Guid.Empty, startupCts.Token).ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) != 0 ||
                Volatile.Read(ref _stopRequested) != 0 ||
                Volatile.Read(ref _disabled) != 0)
            {
                return;
            }

            if (subscription is not null)
            {
                ApplySubscription(subscription);
            }

            var loopCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            _loopCts = loopCts;
            Volatile.Write(ref _started, 1);
            _loopTask = Task.Run(() => RunLoopAsync(loopCts.Token), CancellationToken.None);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Stop owns this cancellation; the start caller did not cancel its operation.
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async ValueTask StopAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _stopped) != 0)
        {
            return;
        }

        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            timeout = s_defaultStopTimeout;
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);
        CancellationToken stopToken = linkedCts.Token;

        Volatile.Write(ref _stopRequested, 1);
        _shutdownCts.Cancel();
        try
        {
            await _startLock.WaitAsync(stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 0)
            {
                _metricCollector?.Disable();
                // A connection can finish cancellation late. Startup retains its lease and token
                // until it drains; cleanup owns the loop resources without extending disposal.
                _ = CleanupAfterStartupAsync();
                _stopCompletion.TrySetResult(true);
            }

            return;
        }

        bool completesStop = false;
        try
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            completesStop = true;

            _loopCts?.Cancel();

            Task? loopTask = _loopTask;
            if (loopTask is not null)
            {
                try
                {
                    await loopTask.WaitAsync(stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Shutdown is bounded by stopToken.
                }
                catch (Exception ex)
                {
                    LogTelemetryLoopFailed(ex);
                }
            }

            if (!stopToken.IsCancellationRequested &&
                Volatile.Read(ref _disabled) == 0 &&
                Volatile.Read(ref _subscription) is { } subscription)
            {
                try
                {
                    await SendTerminatingPushAsync(subscription, stopToken).WaitAsync(stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Shutdown is bounded by stopToken.
                }
            }

            _metricCollector?.Disable();
            CleanupLoop();
        }
        finally
        {
            _startLock.Release();
            if (completesStop)
            {
                _stopCompletion.TrySetResult(true);
            }
        }
    }

    private async Task SendTerminatingPushAsync(ClientTelemetrySubscription subscription, CancellationToken cancellationToken)
    {
        try
        {
            _ = await PushTelemetryAsync(subscription, terminating: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The send retains its lease until a connection finishes observing cancellation.
        }
        catch (Exception ex)
        {
            LogTerminatingPushFailed(ex);
        }
    }

    private async Task CleanupAfterStartupAsync()
    {
        await _startLock.WaitAsync().ConfigureAwait(false);
        try
        {
            CleanupLoop();
        }
        finally
        {
            _startLock.Release();
        }
    }

    private void CleanupLoop()
    {
        Task? loopTask = _loopTask;
        CancellationTokenSource? loopCts = _loopCts;
        _loopCts = null;
        _loopTask = null;
        if (loopTask is not null)
        {
            _ = DisposeLoopAsync(loopTask, loopCts);
        }
        else
        {
            loopCts?.Dispose();
        }
    }

    private async Task DisposeLoopAsync(Task loopTask, CancellationTokenSource? loopCts)
    {
        try
        {
            await loopTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogTelemetryLoopFailed(ex);
        }
        finally
        {
            loopCts?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync(s_defaultStopTimeout).ConfigureAwait(false);
        await _stopCompletion.Task.ConfigureAwait(false);

        // A caller can pass the lifecycle pre-check immediately before disposal marks the manager
        // disposed, then queue on this semaphore. Keep it and the shutdown source alive until
        // the manager becomes unreachable so those callers can drain without ObjectDisposedException.
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            ClientTelemetrySubscription? subscription = Volatile.Read(ref _subscription);
            long lastPushTimestamp = Stopwatch.GetTimestamp();
            bool hasPushed = false;
            bool needsSubscription = subscription is null;
            // StartAsync already made one attempt when it left the subscription unset.
            int failedSubscriptionAttempts = needsSubscription ? 1 : 0;

            while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disabled) == 0)
            {
                if (needsSubscription)
                {
                    if (failedSubscriptionAttempts > 0)
                    {
                        await Task.Delay(GetSubscriptionRetryDelay(failedSubscriptionAttempts), cancellationToken)
                            .ConfigureAwait(false);
                    }

                    ClientTelemetrySubscription? fetched = await TryFetchSubscriptionAsync(
                        subscription?.ClientInstanceId ?? Guid.Empty,
                        cancellationToken).ConfigureAwait(false);

                    if (fetched is null)
                    {
                        failedSubscriptionAttempts++;
                        continue;
                    }

                    ApplySubscription(fetched);
                    subscription = fetched;
                    failedSubscriptionAttempts = 0;
                    needsSubscription = false;

                    if (!hasPushed)
                    {
                        lastPushTimestamp = Stopwatch.GetTimestamp();
                    }
                }

                // KIP-714 staggers the first push across 0.5x to 1.5x of the interval so that a fleet
                // started together does not push in lockstep. Later pushes wait the full interval,
                // which the broker enforces since the previous accepted push.
                int pushIntervalMs = hasPushed
                    ? subscription!.PushIntervalMs
                    : ComputeStaggeredIntervalMs(subscription!.PushIntervalMs);

                await WaitForPushIntervalAsync(lastPushTimestamp, pushIntervalMs, cancellationToken)
                    .ConfigureAwait(false);

                ErrorCode errorCode = await PushTelemetryAsync(
                    subscription,
                    terminating: false,
                    cancellationToken).ConfigureAwait(false);
                lastPushTimestamp = Stopwatch.GetTimestamp();
                hasPushed = true;

                // Both errors mean the subscription is stale: the broker dropped it, or it no longer
                // accepts the compression type the subscription selected. Fetch a new one at once.
                needsSubscription = errorCode is ErrorCode.UnknownSubscriptionId or ErrorCode.UnsupportedCompressionType;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during shutdown.
        }
        catch (Exception ex)
        {
            LogTelemetryLoopFailed(ex);
        }
    }

    private void ApplySubscription(ClientTelemetrySubscription subscription)
    {
        _metricCollector?.Subscribe(subscription.RequestedMetrics, subscription.DeltaTemporality);
        Volatile.Write(ref _subscription, subscription);
    }

    private TimeSpan GetSubscriptionRetryDelay(int failedAttempts)
    {
        return ComputeSubscriptionRetryDelay(failedAttempts, SubscriptionRetryBackoff, SubscriptionRetryMaxBackoff);
    }

    internal static TimeSpan ComputeSubscriptionRetryDelay(int failedAttempts, TimeSpan backoff, TimeSpan maxBackoff)
    {
        double baseMs = backoff.TotalMilliseconds;
        double maxMs = Math.Max(baseMs, maxBackoff.TotalMilliseconds);
        double delayMs = Math.Min(maxMs, baseMs * Math.Pow(2, Math.Min(failedAttempts - 1, 30)));
        // Jitter by +/-20% so clients that lost the same broker do not retry in lockstep.
        return TimeSpan.FromMilliseconds(delayMs * (0.8 + Random.Shared.NextDouble() * 0.4));
    }

    internal static int ComputeStaggeredIntervalMs(int pushIntervalMs)
    {
        int intervalMs = Math.Max(1, pushIntervalMs);
        return (int)Math.Min(int.MaxValue, intervalMs * (0.5 + Random.Shared.NextDouble()));
    }

    // The broker throttles a push that arrives before the push interval has elapsed on its
    // millisecond clock since the previous accepted push, and the deltas collected for that push
    // are lost. Task.Delay can complete up to a timer tick early, so the wait is checked against
    // the high-resolution clock and ends one millisecond past the interval to absorb the broker's
    // millisecond truncation.
    internal static async Task WaitForPushIntervalAsync(
        long lastPushTimestamp,
        int pushIntervalMs,
        CancellationToken cancellationToken)
    {
        // Round up so the tick threshold never falls short of the millisecond threshold.
        long requiredTicks = ((Math.Max(1, pushIntervalMs) + 1L) * Stopwatch.Frequency + 999) / 1000;
        while (true)
        {
            long remainingTicks = requiredTicks - (Stopwatch.GetTimestamp() - lastPushTimestamp);
            if (remainingTicks <= 0)
            {
                return;
            }

            double remainingMs = Math.Min(Math.Ceiling(remainingTicks * 1000d / Stopwatch.Frequency), int.MaxValue);
            await Task.Delay(TimeSpan.FromMilliseconds(remainingMs), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<ClientTelemetrySubscription?> TryFetchSubscriptionAsync(
        Guid clientInstanceId,
        CancellationToken cancellationToken)
    {
        try
        {
            KafkaConnectionLease? leasedConnection = await GetTelemetryConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (leasedConnection is null)
            {
                // Metadata lists no broker yet; the loop retries once it does.
                LogSubscriptionRejected(ErrorCode.BrokerNotAvailable);
                return null;
            }

            using KafkaConnectionLease connectionLease = leasedConnection.Value;
            IKafkaConnection connection = connectionLease.Connection;

            if (!TryGetNegotiatedVersion(
                    connection,
                    ApiKey.GetTelemetrySubscriptions,
                    GetTelemetrySubscriptionsRequest.LowestSupportedVersion,
                    GetTelemetrySubscriptionsRequest.HighestSupportedVersion,
                    out short apiVersion) ||
                !TryGetNegotiatedVersion(
                    connection,
                    ApiKey.PushTelemetry,
                    PushTelemetryRequest.LowestSupportedVersion,
                    PushTelemetryRequest.HighestSupportedVersion,
                    out _))
            {
                Disable();
                return null;
            }

            GetTelemetrySubscriptionsResponse response = await connection.SendAsync<GetTelemetrySubscriptionsRequest, GetTelemetrySubscriptionsResponse>(
                new GetTelemetrySubscriptionsRequest { ClientInstanceId = clientInstanceId },
                apiVersion,
                cancellationToken).ConfigureAwait(false);

            if (response.ErrorCode == ErrorCode.UnsupportedVersion)
            {
                Disable();
                return null;
            }

            if (response.ErrorCode != ErrorCode.None)
            {
                LogSubscriptionRejected(response.ErrorCode);
                if (IsFatalTelemetryError(response.ErrorCode))
                {
                    Disable();
                }

                return null;
            }

            if (!TrySelectCompression(response.AcceptedCompressionTypes, out sbyte compressionType))
            {
                Disable();
                return null;
            }

            Guid assignedClientInstanceId = response.ClientInstanceId != Guid.Empty
                ? response.ClientInstanceId
                : clientInstanceId;

            if (assignedClientInstanceId == Guid.Empty)
            {
                LogSubscriptionRejected(ErrorCode.InvalidRequest);
                return null;
            }

            return new ClientTelemetrySubscription(
                assignedClientInstanceId,
                response.SubscriptionId,
                compressionType,
                response.PushIntervalMs,
                response.TelemetryMaxBytes,
                response.DeltaTemporality,
                response.RequestedMetrics);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogSubscriptionFailed(ex);
            return null;
        }
    }

    private async ValueTask<ErrorCode> PushTelemetryAsync(
        ClientTelemetrySubscription subscription,
        bool terminating,
        CancellationToken cancellationToken)
    {
        try
        {
            KafkaConnectionLease? leasedConnection = await GetTelemetryConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (leasedConnection is null)
            {
                return ErrorCode.BrokerNotAvailable;
            }

            using KafkaConnectionLease connectionLease = leasedConnection.Value;
            IKafkaConnection connection = connectionLease.Connection;

            if (!TryGetNegotiatedVersion(
                    connection,
                    ApiKey.PushTelemetry,
                    PushTelemetryRequest.LowestSupportedVersion,
                    PushTelemetryRequest.HighestSupportedVersion,
                    out short apiVersion))
            {
                Disable();
                return ErrorCode.UnsupportedVersion;
            }

            ClientTelemetryMetricSnapshot metricSnapshot = _metricCollector?.Collect(subscription) ??
                ClientTelemetryMetricSnapshot.Empty(subscription.DeltaTemporality);
            ReadOnlyMemory<byte> payload = _payloadProvider.Collect(subscription, metricSnapshot, terminating);
            if (subscription.TelemetryMaxBytes > 0 && payload.Length > subscription.TelemetryMaxBytes)
            {
                LogTelemetryPayloadTooLarge(payload.Length, subscription.TelemetryMaxBytes);
                payload = ReadOnlyMemory<byte>.Empty;
            }

            PushTelemetryResponse response = await SendPushTelemetryAsync(
                connection,
                subscription,
                terminating,
                payload,
                apiVersion,
                cancellationToken).ConfigureAwait(false);

            if (response.ErrorCode == ErrorCode.TelemetryTooLarge && payload.Length > 0)
            {
                LogTelemetryPayloadRejectedTooLarge(payload.Length);
                payload = ReadOnlyMemory<byte>.Empty;
                response = await SendPushTelemetryAsync(
                    connection,
                    subscription,
                    terminating,
                    payload,
                    apiVersion,
                    cancellationToken).ConfigureAwait(false);
            }

            if (response.ErrorCode == ErrorCode.UnsupportedVersion)
            {
                Disable();
            }
            else if (IsFatalTelemetryError(response.ErrorCode))
            {
                LogPushRejected(response.ErrorCode);
                Disable();
            }
            else if (response.ErrorCode != ErrorCode.None &&
                     response.ErrorCode != ErrorCode.UnknownSubscriptionId &&
                     response.ErrorCode != ErrorCode.UnsupportedCompressionType)
            {
                LogPushRejected(response.ErrorCode);
            }

            return response.ErrorCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogPushFailed(ex, terminating);
            return ErrorCode.NetworkException;
        }
    }

    private static ValueTask<PushTelemetryResponse> SendPushTelemetryAsync(
        IKafkaConnection connection,
        ClientTelemetrySubscription subscription,
        bool terminating,
        ReadOnlyMemory<byte> payload,
        short apiVersion,
        CancellationToken cancellationToken)
    {
        return connection.SendAsync<PushTelemetryRequest, PushTelemetryResponse>(
            new PushTelemetryRequest
            {
                ClientInstanceId = subscription.ClientInstanceId,
                SubscriptionId = subscription.SubscriptionId,
                Terminating = terminating,
                CompressionType = subscription.CompressionType,
                Metrics = payload
            },
            apiVersion,
            cancellationToken);
    }

    // Java ClientTelemetryUtils.maybeFetchErrorIntervalMs: these errors turn telemetry off on
    // either response, because retrying the same request cannot succeed.
    private static bool IsFatalTelemetryError(ErrorCode errorCode)
    {
        return errorCode == ErrorCode.InvalidRequest ||
        errorCode == ErrorCode.InvalidRecord;
    }

    private async ValueTask<KafkaConnectionLease?> GetTelemetryConnectionAsync(CancellationToken cancellationToken)
    {
        int? brokerId = SelectBrokerId();
        return brokerId is null
            ? null
            : await _connectionPool.LeaseConnectionAsync(brokerId.Value, cancellationToken).ConfigureAwait(false);
    }

    private int? SelectBrokerId()
    {
        int controllerId = _metadataManager.Metadata.ControllerId;
        if (controllerId >= 0 && _metadataManager.Metadata.GetBroker(controllerId) is not null)
        {
            return controllerId;
        }

        IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
        return brokers.Count == 0 ? null : brokers[0].NodeId;
    }

    private bool TryGetNegotiatedVersion(
        IKafkaConnection connection,
        ApiKey apiKey,
        short lowestSupportedVersion,
        short highestSupportedVersion,
        out short apiVersion)
    {
        return _metadataManager.TryGetNegotiatedApiVersion(
            connection,
            apiKey,
            lowestSupportedVersion,
            highestSupportedVersion,
            out apiVersion);
    }

    private bool TrySelectCompression(IReadOnlyList<sbyte> acceptedCompressionTypes, out sbyte compressionType)
    {
        compressionType = (sbyte)CompressionType.None;

        if (acceptedCompressionTypes.Count == 0)
        {
            return true;
        }

        for (int i = 0; i < acceptedCompressionTypes.Count; i++)
        {
            if (TryGetTelemetryCompressionType(acceptedCompressionTypes[i], out CompressionType type) &&
                _compressionCodecs.IsSupported(type))
            {
                compressionType = acceptedCompressionTypes[i];
                return true;
            }
        }

        return false;
    }

    private static bool TryGetTelemetryCompressionType(sbyte compressionTypeId, out CompressionType compressionType)
    {
        compressionType = compressionTypeId switch
        {
            0 => CompressionType.None,
            1 => CompressionType.Gzip,
            2 => CompressionType.Snappy,
            3 => CompressionType.Lz4,
            4 => CompressionType.Zstd,
            _ => default
        };

        return compressionTypeId is >= 0 and <= 4;
    }

    private void Disable()
    {
        _metricCollector?.Disable();
        if (Interlocked.Exchange(ref _disabled, 1) == 0)
        {
            _loopCts?.Cancel();
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Client telemetry subscription failed")]
    private partial void LogSubscriptionFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Client telemetry subscription rejected with {ErrorCode}")]
    private partial void LogSubscriptionRejected(ErrorCode errorCode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Client telemetry push failed (terminating={Terminating})")]
    private partial void LogPushFailed(Exception exception, bool terminating);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Client telemetry push rejected with {ErrorCode}")]
    private partial void LogPushRejected(ErrorCode errorCode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Client telemetry terminating push failed")]
    private partial void LogTerminatingPushFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Client telemetry loop failed")]
    private partial void LogTelemetryLoopFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Client telemetry payload too large ({PayloadSize} > {MaxSize}); sending empty payload")]
    private partial void LogTelemetryPayloadTooLarge(int payloadSize, int maxSize);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Client telemetry payload rejected as too large ({PayloadSize}); retrying with empty payload")]
    private partial void LogTelemetryPayloadRejectedTooLarge(int payloadSize);
}
