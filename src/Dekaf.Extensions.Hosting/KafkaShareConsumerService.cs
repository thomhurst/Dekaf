using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Retry;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dekaf.Extensions.Hosting;

/// <summary>
/// Processes acquired share records serially. Successful processing or durable routing accepts
/// a record; Redeliver (the default) releases it and continues; Retry releases it and stops the
/// service; Discard rejects it and continues. A record whose acquisition lock expires is not acknowledged:
/// the broker redelivers it and the service continues. Overrides must not call the consumer or
/// start unobserved work. Long synchronous handlers must yield to allow renewal. Processing must
/// honor cancellation for prompt asynchronous disposal.
/// </summary>
public abstract partial class KafkaShareConsumerService<TKey, TValue> : BackgroundService, IAsyncDisposable
{
    private readonly IKafkaShareConsumer<TKey, TValue> _consumer;
    private readonly ILogger _logger;
    private readonly DeadLetterOptions? _deadLetterOptions;
    private readonly IRetryPolicy? _retryPolicy;
    private readonly IDeadLetterPolicy<TKey, TValue>? _deadLetterPolicy;
    private readonly KafkaShareConsumerServiceOptions _options;
    private readonly CancellationTokenSource _pollCancellation = new();
    private readonly CancellationTokenSource _processingCancellation = new();
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IKafkaProducer<byte[]?, byte[]?>? _producer;
    private readonly AsyncAutoResetSignal _operationCompleted = new(inlineContinuations: true);
    private readonly Action _processingCompletedCallback;
    private Dictionary<string, string>? _retrySourceTopics;
    private AcknowledgeType _recordDisposition;
    private long _lastRenewal;
    // Per-record state: the broker rejected the acquisition before the local deadline, and
    // whether this service renewed the record (a decorated consumer keeps renewal replay state).
    private bool _acquisitionLost;
    private bool _acquisitionRenewed;
    // Set only while a renewal commit runs, so per-partition acknowledgement results can be
    // attributed to the record being renewed rather than to acknowledgements flushed with it.
    private ShareConsumeResult<TKey, TValue>? _renewingRecord;
    private bool _renewalConfirmed;
    private Exception? _acknowledgementFailure;
    // Owned by the execute loop. Restart failures are logged here, deduplicated by cause, so the
    // default OnErrorAsync skips the failure it is handed while _reportedRestartFailure names it.
    private readonly RestartFailureTracker _restartFailures = new(TimeProvider.System);
    private Exception? _reportedRestartFailure;
    private int _shutdownStarted;
    private int _disposeStarted;

    /// <summary>
    /// Creates a hosted share consumer. The service owns consumer and routing producer cleanup. Without a
    /// <paramref name="retryPolicy"/>, it uses the policy set with <c>WithRetryPolicy</c> on the consumer's builder.
    /// </summary>
    protected KafkaShareConsumerService(
        IKafkaShareConsumer<TKey, TValue> consumer, ILogger logger,
        DeadLetterOptions? deadLetterOptions = null, IRetryPolicy? retryPolicy = null,
        KafkaShareConsumerServiceOptions? serviceOptions = null,
        IDeadLetterPolicy<TKey, TValue>? deadLetterPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(logger);
        if (deadLetterPolicy is not null && deadLetterOptions is null)
        {
            throw new ArgumentException("A dead letter policy requires DeadLetterOptions.", nameof(deadLetterPolicy));
        }

        _processingCompletedCallback = _operationCompleted.Signal;
        _consumer = consumer;
        _logger = logger;
        _deadLetterOptions = deadLetterOptions;
        _retryPolicy = retryPolicy ?? (consumer as IProcessingRetryPolicySource)?.RetryPolicy;
        _options = serviceOptions ?? new KafkaShareConsumerServiceOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.ShutdownTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_options.ShutdownTimeout.TotalMilliseconds, uint.MaxValue - 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.RenewalInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_options.RenewalInterval.TotalMilliseconds, int.MaxValue - 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.PollRetryBackoff, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxPollRetryBackoff, _options.PollRetryBackoff);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_options.MaxPollRetryBackoff.TotalMilliseconds, int.MaxValue - 1);
        _deadLetterPolicy = deadLetterPolicy ?? (deadLetterOptions is null
            ? null : new DefaultDeadLetterPolicy<TKey, TValue>(deadLetterOptions));
    }

    internal DeadLetterOptions? ConfiguredDeadLetterOptions => _deadLetterOptions;

    /// <summary>Gets source topics. Configured retry topics are added automatically.</summary>
    protected abstract IEnumerable<string> Topics
    {
        get;
    }

    /// <summary>Processes one acquired record. Acceptance follows only successful completion.</summary>
    protected abstract ValueTask ProcessAsync(ShareConsumeResult<TKey, TValue> result, CancellationToken cancellationToken);

    /// <summary>
    /// Observes processing, polling, initialization, and acknowledgement errors. For a record that cannot be
    /// deserialized, <paramref name="exception"/> is a <see cref="RecordDeserializationException"/> with the record's
    /// coordinates and original bytes, and <paramref name="result"/> is null. The default logs the error at Error,
    /// except a failure the service restarts polling or initialization after: the service logs that itself, with its
    /// stack trace once per cause and a summary while it keeps failing.
    /// </summary>
    protected virtual ValueTask OnErrorAsync(Exception exception, ShareConsumeResult<TKey, TValue>? result, CancellationToken cancellationToken)
    {
        // The service already logged this restart failure at a level that does not repeat a
        // stack trace at Error on every backoff (see ReportRestartFailure).
        if (ReferenceEquals(exception, _reportedRestartFailure))
        {
            return ValueTask.CompletedTask;
        }

        LogFailure(exception, result?.Topic);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Returns Redeliver (Release and continue), Retry (Release and stop), or Discard (Reject and continue).
    /// The default is Redeliver: the broker's delivery count limit eventually archives a record that always fails.
    /// </summary>
    protected virtual ValueTask<MessageFailureDisposition> GetFailureDispositionAsync(
        ShareMessageFailureContext<TKey, TValue> context, CancellationToken cancellationToken)
    {
        return new(MessageFailureDisposition.Redeliver);
    }

    /// <summary>Observes a failed durable retry-topic write.</summary>
    protected virtual ValueTask OnRetryTopicRoutingFailedAsync(Exception exception, ShareConsumeResult<TKey, TValue> result, CancellationToken cancellationToken)
    {
        LogFailure(exception, result.Topic);
        return ValueTask.CompletedTask;
    }

    /// <summary>Observes a failed durable dead-letter write.</summary>
    /// <remarks>
    /// When the record could not be deserialized, the key and value of <paramref name="result"/> are the types' default values.
    /// </remarks>
    protected virtual ValueTask OnDeadLetterRoutingFailedAsync(Exception exception, ShareConsumeResult<TKey, TValue> result, CancellationToken cancellationToken)
    {
        LogFailure(exception, result.Topic);
        return ValueTask.CompletedTask;
    }

    /// <summary>Builds the owned routing producer. Overrides must provide broker-acknowledged durable delivery.</summary>
    protected virtual IKafkaProducer<byte[]?, byte[]?> CreateDeadLetterProducer()
    {
        ProducerBuilder<byte[]?, byte[]?> builder = Kafka.CreateProducer<byte[]?, byte[]?>();
        if (_deadLetterOptions?.BootstrapServers is { } servers)
        {
            builder.WithBootstrapServers(servers);
        }

        _deadLetterOptions?.ConfigureProducer?.Invoke(builder);
        // Routing must be durable even if the callback selected weaker acknowledgements.
        return builder.WithAcks(Acks.All).Build();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using CancellationTokenRegistration stoppingRegistration = stoppingToken.UnsafeRegister(static state =>
            ((KafkaShareConsumerService<TKey, TValue>)state!).BeginShutdown(), this);
        using CancellationTokenRegistration shutdownRegistration = _shutdownCancellation.Token.UnsafeRegister(static state =>
            ((KafkaShareConsumerService<TKey, TValue>)state!).CancelProcessing(), this);
        using CancellationTokenRegistration processingRegistration = _processingCancellation.Token.UnsafeRegister(static state =>
            ((AsyncAutoResetSignal)state!).Signal(), _operationCompleted);
        ShareConsumeResult<TKey, TValue>? current = null;
        bool initialized = false;
        int restartAttempt = 0;
        Exception? executionFailure = null;
        try
        {
            if (_consumer is not IShareConsumerConfiguration { AcknowledgementMode: ShareAcknowledgementMode.Explicit })
            {
                throw new InvalidOperationException("Hosted share consumers require verified Explicit acknowledgement mode. Wrappers must implement IShareConsumerConfiguration.");
            }

            if (_consumer is IHostedShareConsumer hostedConsumer)
            {
                hostedConsumer.ObserveAcknowledgements(ObserveAcknowledgements, _shutdownCancellation.Token);
            }

            if (_deadLetterOptions is not null)
            {
                if (!_deadLetterOptions.AwaitDelivery)
                {
                    throw new InvalidOperationException("Hosted share consumers require AwaitDelivery for durable routing.");
                }

                if (_consumer is not IRawShareRecordAccessor raw)
                {
                    throw new InvalidOperationException("This share consumer does not support raw record capture required for durable routing.");
                }

                raw.EnableRawRecordTracking();
                _producer = CreateDeadLetterProducer();
            }

            string[] topics = BuildTopics();
            // No record is acquired yet, so a transient failure (see ServiceRestartPolicy) delays
            // this consumer instead of faulting the host. Both clients return immediately once
            // initialized, so a restart repeats only the failed work.
            while (true)
            {
                try
                {
                    if (_producer is not null)
                    {
                        await _producer.InitializeAsync(_pollCancellation.Token).ConfigureAwait(false);
                    }

                    await _consumer.InitializeAsync(_pollCancellation.Token).ConfigureAwait(false);
                    initialized = true;
                    _consumer.Subscribe(topics);
                    ReportRecovery();
                    break;
                }
                catch (Exception exception) when (!_pollCancellation.IsCancellationRequested && !_processingCancellation.IsCancellationRequested &&
                    ServiceRestartPolicy.CanRestartAfter(exception))
                {
                    await DelayBeforeRestartAsync(exception, ++restartAttempt).ConfigureAwait(false);
                }
            }

            while (!_pollCancellation.IsCancellationRequested)
            {
                try
                {
                    await using ConfiguredCancelableAsyncEnumerable<ShareConsumeResult<TKey, TValue>>.Enumerator records =
                        _consumer.PollAsync(_pollCancellation.Token).ConfigureAwait(false).GetAsyncEnumerator();
                    // A record that cannot be deserialized ends this poll. With a dead letter queue it is
                    // handled like any other failed record, and a new poll continues after it.
                    RecordDeserializationException? deserializationFailure = null;
                    while (deserializationFailure is null)
                    {
                        ShareConsumeResult<TKey, TValue> record;
                        try
                        {
                            if (!await records.MoveNextAsync())
                            {
                                break;
                            }

                            record = records.Current;
                        }
                        catch (RecordDeserializationException exception) when (CanDeadLetter(exception))
                        {
                            deserializationFailure = exception;
                            record = (ShareConsumeResult<TKey, TValue>)exception.ShareRecord!;
                        }

                        current = record;
                        restartAttempt = 0;
                        ReportRecovery();
                        if (_acknowledgementFailure is { } pollFailure)
                        {
                            ExceptionDispatchInfo.Capture(pollFailure).Throw();
                        }

                        if (Volatile.Read(ref _shutdownStarted) != 0)
                        {
                            break;
                        }

                        _lastRenewal = _consumer is IHostedShareConsumer acquisition
                            ? acquisition.AcquisitionStartedTimestamp : Stopwatch.GetTimestamp();
                        _acquisitionLost = false;
                        _acquisitionRenewed = false;
                        if (IsAcquisitionLockExpired())
                        {
                            // A serially processed batch can outlive its lock. The broker
                            // already redelivers this record; never process it without a lock.
                            AbandonExpiredAcquisition(record);
                            current = null;
                            continue;
                        }

                        CancellationToken processingToken = _processingCancellation.Token;
                        _recordDisposition = AcknowledgeType.Accept;
                        Exception? processingFailure = deserializationFailure;
                        while (true)
                        {
                            try
                            {
                                ValueTask operation = processingFailure is null
                                    ? BeginProcessingAsync(record, processingToken)
                                    : HandleFailureAsync(processingFailure, record, processingToken);
                                Exception? renewalFailure = null;
                                if (!operation.IsCompleted)
                                {
                                    // Register one cached callback, without converting an application
                                    // ValueTask to Task or allocating a per-record async wrapper.
                                    operation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_processingCompletedCallback);
                                    while (!operation.IsCompleted)
                                    {
                                        long renewalStarted = 0L;
                                        try
                                        {
                                            if (processingToken.IsCancellationRequested || _acquisitionLost)
                                            {
                                                // A ValueTask backed by IValueTaskSource permits only one
                                                // completion registration. Keep waiting on our reusable signal
                                                // until the original operation completes; never await it twice.
                                                // A lapsed lock stops renewal; the record is abandoned afterwards.
                                                await _operationCompleted.WaitAsync(Timeout.Infinite).ConfigureAwait(false);
                                                continue;
                                            }

                                            if (await _operationCompleted.WaitAsync(GetRenewalDelayMs()).ConfigureAwait(false))
                                            {
                                                continue;
                                            }

                                            if (operation.IsCompleted)
                                            {
                                                break;
                                            }

                                            if (IsAcquisitionLockExpired())
                                            {
                                                _acquisitionLost = true;
                                                continue;
                                            }

                                            renewalStarted = Stopwatch.GetTimestamp();
                                            _acquisitionRenewed = true;
                                            _renewalConfirmed = false;
                                            _renewingRecord = record;
                                            _consumer.Acknowledge(record, AcknowledgeType.Renew);
                                            await _consumer.CommitAsync(processingToken).ConfigureAwait(false);
                                            _lastRenewal = renewalStarted;
                                        }
                                        catch (Exception exception) when (IsStaleAcquisitionFailure(exception))
                                        {
                                            // The commit also flushes acknowledgements of earlier records, so the
                                            // rejected partition may not be this record's. Per-partition results
                                            // (ObserveAcknowledgements) decide for the built-in consumer: a rejected
                                            // renewal marks the acquisition lost, a confirmed one extends the lock.
                                            // A decorated consumer reports none, so assume this lock was rejected.
                                            if (_consumer is not IHostedShareConsumer)
                                            {
                                                _acquisitionLost = true;
                                            }
                                            else if (_renewalConfirmed && !_acquisitionLost)
                                            {
                                                _lastRenewal = renewalStarted;
                                            }

                                            LogStaleAcquisition(exception, record.Topic, record.Partition);
                                        }
                                        catch (Exception exception) when (IsRecoverableAcknowledgementFailure(exception))
                                        {
                                            // The consumer keeps the renewal pending and the next attempt resends
                                            // it; until one is confirmed the lock keeps its previous deadline.
                                            if (_consumer is IHostedShareConsumer && _renewalConfirmed && !_acquisitionLost)
                                            {
                                                _lastRenewal = renewalStarted;
                                            }

                                            LogRecoverableAcknowledgementFailure(exception, record.Topic, record.Partition);
                                        }
                                        catch (Exception exception)
                                        {
                                            renewalFailure ??= exception;
                                            CancelProcessing();
                                        }
                                        finally
                                        {
                                            _renewingRecord = null;
                                        }
                                    }
                                }

                                try
                                {
                                    // Already complete: this consumes the result once without registering
                                    // another continuation on a single-use application ValueTask.
                                    await operation.ConfigureAwait(false);
                                }
                                catch (Exception exception) when (renewalFailure is not null)
                                {
                                    LogFailure(exception, record.Topic);
                                }

                                if (renewalFailure is not null)
                                {
                                    ExceptionDispatchInfo.Capture(renewalFailure).Throw();
                                }

                                break;
                            }
                            catch (Exception exception) when (processingFailure is null && !processingToken.IsCancellationRequested)
                            {
                                processingFailure = exception;
                            }
                        }

                        processingToken.ThrowIfCancellationRequested();
                        if (IsAcquisitionLockExpired())
                        {
                            AbandonExpiredAcquisition(record);
                        }
                        else
                        {
                            _consumer.Acknowledge(record, _recordDisposition);
                        }

                        current = null;
                        if (Volatile.Read(ref _shutdownStarted) != 0)
                        {
                            break;
                        }
                    }

                    if (deserializationFailure is null)
                    {
                        break;
                    }
                }
                catch (Exception exception) when (current is null && _acknowledgementFailure is null &&
                    !_pollCancellation.IsCancellationRequested && !_processingCancellation.IsCancellationRequested &&
                    (ServiceRestartPolicy.CanRestartPollAfter(exception) ||
                     IsStaleAcquisitionFailure(exception) || IsRecoverableAcknowledgementFailure(exception)))
                {
                    // The failed iterator has been disposed. Start a new poll after backoff;
                    // never retry processing or acknowledgement failures as polling failures.
                    // A poll also sends pending acknowledgements before fetching and throws the
                    // CommitAsync wrapper when they fail. The per-partition results already
                    // reached ObserveAcknowledgements, which records any failure that loses a
                    // decision, so a stale or recoverable failure here only restarts the poll.
                    await DelayBeforeRestartAsync(exception, ++restartAttempt).ConfigureAwait(false);
                }
            }

            if (_acknowledgementFailure is { } acknowledgementFailure)
            {
                ExceptionDispatchInfo.Capture(acknowledgementFailure).Throw();
            }
        }
        catch (OperationCanceledException) when (_pollCancellation.IsCancellationRequested || _processingCancellation.IsCancellationRequested)
        {
            if (_acknowledgementFailure is { } failure)
            {
                executionFailure = failure;
                await OnErrorAsync(failure, current, CancellationToken.None).ConfigureAwait(false);
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
        catch (Exception exception)
        {
            executionFailure = exception;
            await OnErrorAsync(exception, current, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            BeginShutdown();
            // All consumer operations and cleanup stay on this execution chain. StopAsync never
            // disposes a consumer that is still used by an uncooperative application handler.
            if (current is not null && initialized)
            {
                try
                {
                    _consumer.Acknowledge(current, AcknowledgeType.Release);
                }
                catch (Exception exception)
                {
                    LogFailure(exception, current.Topic);
                }
            }

            if (initialized)
            {
                try
                {
                    await _consumer.CommitAsync(_shutdownCancellation.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (IsStaleAcquisitionFailure(exception))
                {
                    LogStaleAcquisition(exception, null, null);
                }
                catch (Exception exception) when (IsRecoverableAcknowledgementFailure(exception))
                {
                    // Unsent decisions leave their records locked until the broker redelivers them.
                    LogRecoverableAcknowledgementFailure(exception, null, null);
                }
                catch (Exception exception)
                {
                    _acknowledgementFailure ??= exception;
                    LogFailure(exception, null);
                }

                try
                {
                    await _consumer.CloseAsync(_shutdownCancellation.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogFailure(exception, null);
                }
            }

            if (_producer is not null)
            {
                try
                {
                    await _producer.FlushAsync(_shutdownCancellation.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogFailure(exception, null);
                }
            }

            if (executionFailure is null && _acknowledgementFailure is { } finalAcknowledgementFailure)
            {
                await OnErrorAsync(finalAcknowledgementFailure, current, CancellationToken.None).ConfigureAwait(false);
                ExceptionDispatchInfo.Capture(finalAcknowledgementFailure).Throw();
            }
        }
    }

    /// <summary>
    /// Whether a record that could not be deserialized goes to the dead-letter topic. A failure that the
    /// record did not cause (see <see cref="DeserializationFailure"/>) is a polling failure instead: it would
    /// otherwise move every readable record there.
    /// </summary>
    private bool CanDeadLetter(RecordDeserializationException exception)
    {
        return _deadLetterPolicy is not null
            && exception.ShareRecord is ShareConsumeResult<TKey, TValue>
            && DeserializationFailure.IsCausedByRecord(exception);
    }

    // The previous count comes from a record header, so it can be any positive value.
    private static int AddFailures(int previousFailures, int failures)
    {
        return (int)Math.Min(int.MaxValue, (long)previousFailures + failures);
    }

    private async Task DelayBeforeRestartAsync(Exception exception, int restartAttempt)
    {
        TimeSpan delay = ServiceRestartPolicy.GetDelay(_options.PollRetryBackoff, _options.MaxPollRetryBackoff, restartAttempt);
        ReportRestartFailure(exception, restartAttempt, delay);
        _reportedRestartFailure = exception;
        try
        {
            await OnErrorAsync(exception, null, _pollCancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            _reportedRestartFailure = null;
        }

        await Task.Delay(delay, _pollCancellation.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Logs a restartable failure: the first failure of each cause with its stack trace (at Error for
    /// an authorization failure, which needs an ACL change), repeats at Debug, and a summary without
    /// the stack trace once per <see cref="RestartFailureTracker.SummaryInterval"/>.
    /// </summary>
    private void ReportRestartFailure(Exception exception, int restartAttempt, TimeSpan delay)
    {
        RestartFailureReport report = _restartFailures.Observe(exception);
        if (report.Kind == RestartFailureReportKind.NewCause)
        {
            LogServiceRestarting(exception, report.Level, restartAttempt, delay, RestartFailureTracker.SummaryInterval);
            return;
        }

        if (!_logger.IsEnabled(report.Level))
        {
            return;
        }

        string exceptionType = exception.GetType().Name;
        if (report.Kind == RestartFailureReportKind.Summary)
        {
            LogServiceStillFailing(
                report.Level, exceptionType, exception.Message, report.FailureCount, report.Elapsed, restartAttempt, delay);
        }
        else
        {
            LogServiceRestartRepeated(exceptionType, exception.Message, report.FailureCount, restartAttempt, delay);
        }
    }

    private void ReportRecovery()
    {
        if (_restartFailures.TryRecover(out int failureCount, out TimeSpan elapsed))
        {
            LogServiceRecovered(failureCount, elapsed);
        }
    }

    private void ObserveAcknowledgements(ReadOnlySpan<ShareAcknowledgementCommitResult> results)
    {
        foreach (ref readonly ShareAcknowledgementCommitResult result in results)
        {
            if (result.Exception is not { } exception)
            {
                if (IsRenewing(result))
                {
                    _renewalConfirmed = true;
                }

                continue;
            }

            if (IsStaleAcquisitionFailure(exception))
            {
                // Rejected acquisitions are redelivered by the broker, so at-least-once still holds.
                if (IsRenewing(result))
                {
                    _acquisitionLost = true;
                }

                LogStaleAcquisition(exception, result.TopicPartition.Topic, result.TopicPartition.Partition);
                continue;
            }

            if (IsRecoverableAcknowledgementFailure(exception, reportedByConsumer: true))
            {
                LogRecoverableAcknowledgementFailure(exception, result.TopicPartition.Topic, result.TopicPartition.Partition);
                continue;
            }

            _acknowledgementFailure ??= exception;
            _pollCancellation.Cancel();
        }
    }

    private bool IsRenewing(ShareAcknowledgementCommitResult result)
    {
        return _renewingRecord is { } renewing && renewing.Partition == result.TopicPartition.Partition &&
            renewing.TopicId == result.TopicId && string.Equals(renewing.Topic, result.TopicPartition.Topic, StringComparison.Ordinal);
    }

    private bool IsAcquisitionLockExpired()
    {
        return _acquisitionLost ||
        _consumer.AcquisitionLockTimeoutMs is > 0 and var timeout &&
        Stopwatch.GetElapsedTime(_lastRenewal).TotalMilliseconds >= timeout;
    }

    private void AbandonExpiredAcquisition(ShareConsumeResult<TKey, TValue> record)
    {
        // Any acknowledgement would be rejected with INVALID_RECORD_STATE and fail the other
        // acknowledgements for the partition, so send none. The broker redelivers the record.
        if (_consumer is IHostedShareConsumer hostedConsumer)
        {
            hostedConsumer.AbandonAcquisition(new(record.Topic, record.Partition), record.Offset, record.AcquisitionTopic);
        }
        else if (_acquisitionRenewed)
        {
            // A decorated consumer cannot forward abandonment. Without a terminal outcome the
            // wrapped consumer would replay its renewed copy locally; Release clears that state
            // whether the broker accepts it or rejects it as stale.
            _consumer.Acknowledge(record, AcknowledgeType.Release);
        }

        LogAcquisitionLockExpired(record.Topic, record.Partition, record.Offset);
    }

    // INVALID_RECORD_STATE: the broker no longer holds the acquisition for this member, usually
    // because its lock expired. CommitAsync reports a partition failure as the inner exception.
    private static bool IsStaleAcquisitionFailure(Exception exception)
    {
        return exception is KafkaException { ErrorCode: ErrorCode.InvalidRecordState } or
            KafkaException { ErrorCode: null, InnerException: KafkaException { ErrorCode: ErrorCode.InvalidRecordState } };
    }

    // A failure no acknowledgement decision is lost to. The consumer keeps the acknowledgements of a
    // transient failure pending and resends them. Once the member or share session that acquired the
    // records is gone, the broker redelivers them when their locks expire. CommitAsync reports a
    // partition failure as the inner exception. An ObjectDisposedException the consumer reports as a
    // request outcome is a pooled connection retired between lease and write; one thrown directly by
    // a disposed consumer stays terminal.
    private static bool IsRecoverableAcknowledgementFailure(Exception exception, bool reportedByConsumer = false)
    {
        if (exception is KafkaException { ErrorCode: null, IsRetriable: false, InnerException: { } inner })
        {
            exception = inner;
            reportedByConsumer = true;
        }

        return exception switch
        {
            ObjectDisposedException => reportedByConsumer,
            KafkaException { IsRetriable: true } or KafkaTimeoutException => true,
            KafkaException
            {
                ErrorCode: ErrorCode.UnknownMemberId or ErrorCode.FencedMemberEpoch
                    or ErrorCode.ShareSessionNotFound or ErrorCode.InvalidShareSessionEpoch
            } => true,
            TimeoutException or IOException or SocketException => true,
            // A connection that kept closing during setup, or a broker route not learned yet.
            _ => TransportFailureClassifier.IsClientRoutingFailure(exception)
        };
    }

    private ValueTask BeginProcessingAsync(ShareConsumeResult<TKey, TValue> record, CancellationToken cancellationToken)
    {
        if (_retrySourceTopics?.ContainsKey(record.Topic) == true &&
            RetryTopicHeaders.TryGetDueAt(record.Headers, out DateTimeOffset dueAt) && dueAt > DateTimeOffset.UtcNow)
        {
            return ProcessWhenDueAsync(record, dueAt, cancellationToken);
        }

        return ProcessAsync(record, cancellationToken);
    }

    private async ValueTask ProcessWhenDueAsync(ShareConsumeResult<TKey, TValue> record,
        DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        while (dueAt > DateTimeOffset.UtcNow)
        {
            TimeSpan remaining = dueAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, int.MaxValue - 1)), cancellationToken).ConfigureAwait(false);
        }

        await ProcessAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private int GetRenewalDelayMs()
    {
        double intervalMs = _options.RenewalInterval.TotalMilliseconds;
        if (_consumer.AcquisitionLockTimeoutMs is > 0 and var timeout)
        {
            double remaining = timeout - Stopwatch.GetElapsedTime(_lastRenewal).TotalMilliseconds;
            intervalMs = Math.Min(intervalMs, remaining / 3);
        }

        return (int)Math.Max(1, intervalMs);
    }

    private void CancelProcessing()
    {
        try
        {
            _processingCancellation.Cancel();
        }
        catch (Exception exception)
        {
            LogFailure(exception, null);
        }
    }

    private async ValueTask HandleFailureAsync(Exception exception,
        ShareConsumeResult<TKey, TValue> record, CancellationToken cancellationToken)
    {
        string? sourceTopic = record.Topic;
        bool isRetryTopic = _retrySourceTopics is not null && _retrySourceTopics.TryGetValue(record.Topic, out sourceTopic);
        sourceTopic ??= record.Topic;
        int previousFailures = isRetryTopic ? RetryTopicHeaders.GetFailureCount(record.Headers) : 0;
        int attempt = 1;
        RetryTopicOptions? retryTopics = _deadLetterOptions?.RetryTopics;
        // Set only when reading this record failed, not when ProcessAsync threw such an exception. The same
        // bytes fail again, so the record goes to the dead-letter topic without another attempt.
        RecordDeserializationException? undeserialized = exception is RecordDeserializationException failed &&
            ReferenceEquals(failed.ShareRecord, record) ? failed : null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // No result: an override could not tell its default key and value from deserialized ones.
            await OnErrorAsync(exception, undeserialized is null ? record : null, cancellationToken).ConfigureAwait(false);
            // The broker already redelivers a record whose lock lapsed. Never retry or route it
            // without a lock; the caller abandons it instead of acknowledging.
            if (IsAcquisitionLockExpired())
            {
                return;
            }

            TimeSpan? delay = undeserialized is null ? _retryPolicy?.GetNextDelay(attempt, exception) : null;
            bool retryInPlace = undeserialized is null && (delay is not null ||
                (_retryPolicy is null && retryTopics?.IsEnabled != true &&
                    attempt < (_deadLetterOptions?.MaxFailures ?? 1)));
            if (retryInPlace)
            {
                if (delay is not null)
                {
                    await Task.Delay(delay.Value, cancellationToken).ConfigureAwait(false);
                    if (IsAcquisitionLockExpired())
                    {
                        return;
                    }
                }

                attempt++;
                try
                {
                    await ProcessAsync(record, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception next) when (next is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    exception = next;
                    continue;
                }
            }

            int failureCount = AddFailures(previousFailures, attempt);
            Serialization.Headers routingHeaders = BuildRoutingHeaders(record, sourceTopic, isRetryTopic);
            var converted = new ConsumeResult<TKey, TValue>(record.Topic, record.Partition, record.Offset,
                record.Key, record.Value, routingHeaders, record.TimestampMs, TimestampType.CreateTime, null);
            Exception? routingException = null;
            MessageFailureStage stage = MessageFailureStage.Processing;
            bool exhausted = false;
            if (undeserialized is null && retryTopics?.IsEnabled == true)
            {
                if (retryTopics.TryGetRetryTopic(sourceTopic, AddFailures(previousFailures, 1), out string topic, out TimeSpan retryDelay))
                {
                    // Each routing write and the disposition start only while the lock is held. A write
                    // already in flight is not cancelled: a cancelled produce may still be delivered, so
                    // cancellation cannot remove the duplicate, only hide whether it happened.
                    if (IsAcquisitionLockExpired())
                    {
                        return;
                    }

                    stage = MessageFailureStage.RetryTopicRouting;
                    try
                    {
                        await RouteAsync(record, topic, RetryTopicHeaders.Build(converted,
                            previousFailures + 1, retryDelay, DateTimeOffset.UtcNow + retryDelay), cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        routingException = failure;
                        await OnRetryTopicRoutingFailedAsync(failure, record, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    exhausted = true;
                }
            }

            if (IsAcquisitionLockExpired())
            {
                return;
            }

            if (_deadLetterPolicy is not null && (exhausted || undeserialized is not null ||
                _deadLetterPolicy.ShouldDeadLetter(converted, exception, failureCount)))
            {
                stage = MessageFailureStage.DeadLetterRouting;
                try
                {
                    await RouteAsync(record, _deadLetterPolicy.GetDeadLetterTopic(sourceTopic),
                        DeadLetterHeaders.Build(converted, exception, failureCount, _deadLetterOptions!.IncludeExceptionInHeaders),
                        cancellationToken, undeserialized).ConfigureAwait(false);
                    return;
                }
                catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    routingException = failure;
                    await OnDeadLetterRoutingFailedAsync(failure, record, cancellationToken).ConfigureAwait(false);
                }

                if (IsAcquisitionLockExpired())
                {
                    return;
                }
            }

            MessageFailureDisposition disposition = await GetFailureDispositionAsync(new ShareMessageFailureContext<TKey, TValue>(record,
                exception, attempt, failureCount, stage, routingException), cancellationToken).ConfigureAwait(false);
            if (disposition == MessageFailureDisposition.Discard)
            {
                _recordDisposition = AcknowledgeType.Reject;
                return;
            }

            if (disposition == MessageFailureDisposition.Redeliver)
            {
                _recordDisposition = AcknowledgeType.Release;
                return;
            }

            if (disposition != MessageFailureDisposition.Retry)
            {
                throw new InvalidOperationException($"Unsupported message failure disposition: {disposition}.");
            }

            ExceptionDispatchInfo.Capture(routingException ?? exception).Throw();
        }
    }

    private async ValueTask RouteAsync(ShareConsumeResult<TKey, TValue> record, string topic,
        Dekaf.Serialization.Headers headers, CancellationToken cancellationToken,
        RecordDeserializationException? undeserialized = null)
    {
        // The exception owns the original bytes of a record that was never delivered.
        byte[]? key = undeserialized?.KeyData;
        byte[]? value = undeserialized?.ValueData;
        if (_producer is null || (undeserialized is null && (_consumer is not IRawShareRecordAccessor raw ||
            !raw.TryGetRawRecord(new TopicPartitionOffset(record.Topic, record.Partition, record.Offset), out key, out value))))
        {
            throw new InvalidOperationException("Raw record data is unavailable; the source record cannot be accepted.");
        }

        await _producer.ProduceAsync(new ProducerMessage<byte[]?, byte[]?>
        {
            Topic = topic,
            Key = key,
            Value = value,
            Headers = headers
        }, cancellationToken).ConfigureAwait(false);
    }

    private string[] BuildTopics()
    {
        string[] source = Topics.ToArray();
        if (_deadLetterOptions?.RetryTopics is not { IsEnabled: true } retryTopics)
        {
            return source;
        }

        var sourceTopics = new HashSet<string>(source, StringComparer.Ordinal);
        var topics = new HashSet<string>(source, StringComparer.Ordinal);
        _retrySourceTopics = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string topic in source)
        {
            foreach (string retryTopic in retryTopics.GetRetryTopics(topic))
            {
                topics.Add(retryTopic);
                // Explicit source topics never inherit retry-control semantics from their names.
                if (sourceTopics.Contains(retryTopic))
                {
                    continue;
                }

                if (_retrySourceTopics.TryGetValue(retryTopic, out string? existingSource) && existingSource != topic)
                {
                    throw new InvalidOperationException($"Retry topic '{retryTopic}' belongs to multiple source topics.");
                }

                _retrySourceTopics[retryTopic] = topic;
            }
        }

        return topics.ToArray();
    }

    private static Dekaf.Serialization.Headers BuildRoutingHeaders(
        ShareConsumeResult<TKey, TValue> record, string sourceTopic, bool isRetryTopic)
    {
        // Error path only. Keep the original record intact for application hooks, and strip
        // source-supplied retry controls before either shared header builder can interpret them.
        var headers = new Dekaf.Serialization.Headers(record.Headers.Count + 1);
        for (int index = 0; index < record.Headers.Count; index++)
        {
            Serialization.Header header = record.Headers[index];
            if (header.Key == RetryTopicHeaders.SourceTopicKey || (!isRetryTopic && header.Key is
                RetryTopicHeaders.SourcePartitionKey or RetryTopicHeaders.SourceOffsetKey or
                RetryTopicHeaders.FailureCountKey or RetryTopicHeaders.DelayMsKey or RetryTopicHeaders.DueTimestampMsKey))
            {
                continue;
            }

            headers.Add(header);
        }
        // Topic membership, not a message header, determines the original source topic.
        if (isRetryTopic)
        {
            headers.Add(RetryTopicHeaders.SourceTopicKey, sourceTopic);
        }

        return headers;
    }

    private void BeginShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
        {
            return;
        }

        _shutdownCancellation.CancelAfter(_options.ShutdownTimeout);
        _pollCancellation.Cancel();
        if (!_options.DrainOnShutdown)
        {
            CancelProcessing();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginShutdown();
        using CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(static state =>
            ((CancellationTokenSource)state!).Cancel(), _shutdownCancellation);
        try
        {
            await base.StopAsync(_shutdownCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownCancellation.IsCancellationRequested) { }
    }

    public override void Dispose()
    {
        // BackgroundService has only a synchronous disposal API. Cancel immediately; the
        // asynchronous cleanup chain observes errors and waits for all application work.
        base.Dispose();
        _ = DisposeAsync();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            await _disposed.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            BeginShutdown();
            CancelProcessing();
            base.Dispose();
            if (ExecuteTask is not null)
            {
                try
                {
                    await ExecuteTask.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogFailure(exception, null);
                }
            }

            if (_producer is not null)
            {
                try
                {
                    await _producer.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogFailure(exception, null);
                }
            }

            try
            {
                await _consumer.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogFailure(exception, null);
            }
        }
        finally
        {
            _operationCompleted.Dispose();
            _pollCancellation.Dispose();
            _processingCancellation.Dispose();
            _shutdownCancellation.Dispose();
            _disposed.TrySetResult();
            GC.SuppressFinalize(this);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Share consumer service operation failed for {Topic}")]
    private partial void LogFailure(Exception exception, string? topic);

    [LoggerMessage(Message = "Share consumer initialization, subscription, or polling failed; restart attempt {RestartAttempt} in {Delay}. Further failures with the same cause are summarised every {SummaryInterval}")]
    private partial void LogServiceRestarting(Exception exception, LogLevel level, int restartAttempt, TimeSpan delay, TimeSpan summaryInterval);

    [LoggerMessage(Message = "Share consumer service is still failing with {ExceptionType}: {ExceptionMessage} after {FailureCount} consecutive attempts over {Elapsed}; restart attempt {RestartAttempt} in {Delay}")]
    private partial void LogServiceStillFailing(
        LogLevel level, string exceptionType, string exceptionMessage, int failureCount, TimeSpan elapsed, int restartAttempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Share consumer service failed again with {ExceptionType}: {ExceptionMessage} ({FailureCount} consecutive attempts); restart attempt {RestartAttempt} in {Delay}")]
    private partial void LogServiceRestartRepeated(
        string exceptionType, string exceptionMessage, int failureCount, int restartAttempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Share consumer service recovered after {FailureCount} failed attempts over {Elapsed}")]
    private partial void LogServiceRecovered(int failureCount, TimeSpan elapsed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Acquisition lock for {Topic}[{Partition}]@{Offset} expired; the record was not acknowledged and will be redelivered")]
    private partial void LogAcquisitionLockExpired(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The broker rejected acknowledgements for {Topic}[{Partition}] because it no longer holds their acquisitions; the records will be redelivered")]
    private partial void LogStaleAcquisition(Exception exception, string? topic, int? partition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Acknowledgements for {Topic}[{Partition}] failed with a recoverable error; they stay pending for retry or the broker redelivers the records")]
    private partial void LogRecoverableAcknowledgementFailure(Exception exception, string? topic, int? partition);
}
