using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Retry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dekaf.Extensions.Hosting;

/// <summary>
/// Base class for hosted services that consume from Kafka.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public abstract partial class KafkaConsumerService<TKey, TValue> : BackgroundService, IAsyncDisposable
{
    private readonly IKafkaConsumer<TKey, TValue> _consumer;
    private readonly ILogger _logger;
    private readonly DeadLetterOptions? _deadLetterOptions;
    private readonly IDeadLetterPolicy<TKey, TValue>? _deadLetterPolicy;
    private readonly IRetryPolicy? _retryPolicy;
    private readonly RetryTopicOptions? _retryTopicOptions;
    private readonly KafkaConsumerServiceOptions _serviceOptions;
    private readonly object _postponementsLock = new();
    private readonly Dictionary<TopicPartition, PartitionPostponement> _postponements = [];
    private readonly Dictionary<TopicPartition, Redelivery> _redeliveries = [];
    // Decides whether the member still owns a record's partition under the ownership the record
    // was fetched in (the consumer compares the record's fetch generation with the partition's
    // ownership). Null for a decorated consumer, whose failure paths act as before.
    private readonly IConsumerRecordOwnership<TKey, TValue>? _recordOwnership;
    private readonly IConsumerFetchControl? _fetchControl;
    // Counts rebalance callbacks: distinguishes an identical postponement replayed after a
    // reassignment. Guarded by _postponementsLock.
    private int _rebalanceEpoch;
    // The in-flight record's pending local retry backoff, ended early by a rebalance callback for
    // its partition. Guarded by _postponementsLock; set only while a backoff is awaited.
    private RetryBackoff? _retryBackoff;
    // Maps each subscribed retry topic to its configured source topic. Only records from these
    // topics carry retry-control headers this service trusts. Null until first built.
    private Dictionary<string, string>? _retrySourceTopics;
    private IKafkaProducer<byte[]?, byte[]?>? _dlqProducer;
    private int _disposeStarted;
    private volatile bool _hasInDoubtFailedRecord;
    private volatile bool _consumerInitialized;
    private readonly RestartFailureTracker _restartFailures = new(TimeProvider.System);
    private static readonly TimeSpan s_maxPostponementDelayChunk = TimeSpan.FromMilliseconds(int.MaxValue - 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="KafkaConsumerService{TKey, TValue}"/> class.
    /// </summary>
    /// <param name="consumer">The Kafka consumer instance.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="deadLetterOptions">Optional dead letter queue configuration.</param>
    /// <param name="retryPolicy">Optional retry policy for message processing failures. Defaults to the policy
    /// set with <c>WithRetryPolicy</c> on the consumer's builder.</param>
    /// <param name="serviceOptions">Optional shutdown and service behavior configuration.</param>
    protected KafkaConsumerService(
        IKafkaConsumer<TKey, TValue> consumer,
        ILogger logger,
        DeadLetterOptions? deadLetterOptions = null,
        IRetryPolicy? retryPolicy = null,
        KafkaConsumerServiceOptions? serviceOptions = null)
        : this(consumer, logger, deadLetterOptions, retryPolicy, serviceOptions, deadLetterPolicy: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="KafkaConsumerService{TKey, TValue}"/> class.
    /// </summary>
    /// <param name="consumer">The Kafka consumer instance.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="deadLetterOptions">Optional dead letter queue configuration.</param>
    /// <param name="retryPolicy">Optional retry policy for message processing failures. Defaults to the policy
    /// set with <c>WithRetryPolicy</c> on the consumer's builder.</param>
    /// <param name="serviceOptions">Optional shutdown and service behavior configuration.</param>
    /// <param name="deadLetterPolicy">Optional custom routing policy. Defaults to
    /// <see cref="DefaultDeadLetterPolicy{TKey, TValue}"/> built from <paramref name="deadLetterOptions"/>.
    /// Requires <paramref name="deadLetterOptions"/>, which configures the DLQ producer.</param>
    protected KafkaConsumerService(
        IKafkaConsumer<TKey, TValue> consumer,
        ILogger logger,
        DeadLetterOptions? deadLetterOptions,
        IRetryPolicy? retryPolicy,
        KafkaConsumerServiceOptions? serviceOptions,
        IDeadLetterPolicy<TKey, TValue>? deadLetterPolicy)
    {
        if (deadLetterPolicy is not null && deadLetterOptions is null)
        {
            throw new ArgumentException(
                "deadLetterPolicy requires deadLetterOptions, which configures the DLQ producer.",
                nameof(deadLetterPolicy));
        }

        _consumer = consumer;
        _recordOwnership = consumer as IConsumerRecordOwnership<TKey, TValue>;
        _fetchControl = consumer as IConsumerFetchControl;
        _logger = logger;
        _deadLetterOptions = deadLetterOptions;
        _retryPolicy = retryPolicy ?? (consumer as IProcessingRetryPolicySource)?.RetryPolicy;
        _retryTopicOptions = deadLetterOptions?.RetryTopics;
        _serviceOptions = serviceOptions ?? new KafkaConsumerServiceOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_serviceOptions.PollRetryBackoff, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(_serviceOptions.MaxPollRetryBackoff, _serviceOptions.PollRetryBackoff);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_serviceOptions.MaxPollRetryBackoff.TotalMilliseconds, int.MaxValue - 1);

        // CancellationTokenSource.CancelAfter and Task.WaitAsync reject values outside this range.
        if (_serviceOptions.ShutdownTimeout != Timeout.InfiniteTimeSpan)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(_serviceOptions.ShutdownTimeout, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(_serviceOptions.ShutdownTimeout.TotalMilliseconds, uint.MaxValue - 1);
        }

        if (deadLetterOptions is not null)
        {
            _deadLetterPolicy = deadLetterPolicy ?? new DefaultDeadLetterPolicy<TKey, TValue>(deadLetterOptions);
        }
    }

    /// <summary>
    /// Gets the dead letter configuration this service was constructed with, if any.
    /// Used by registration helpers to verify DLQ options registered in DI actually
    /// reached the base constructor.
    /// </summary>
    internal DeadLetterOptions? ConfiguredDeadLetterOptions => _deadLetterOptions;

    /// <summary>
    /// Gets the topics to subscribe to.
    /// </summary>
    protected abstract IEnumerable<string> Topics
    {
        get;
    }

    /// <summary>
    /// Processes a consumed message.
    /// </summary>
    protected abstract ValueTask ProcessAsync(ConsumeResult<TKey, TValue> result, CancellationToken cancellationToken);

    /// <summary>
    /// Called when an error occurs during message processing, or when a dead letter queue is
    /// configured and a record cannot be deserialized.
    /// </summary>
    /// <param name="exception">The failure. For a record that cannot be deserialized, a
    /// <see cref="RecordDeserializationException"/> with the record's coordinates and original bytes.</param>
    /// <param name="result">The failed record, or null when it could not be deserialized.</param>
    /// <param name="cancellationToken">Cancelled when the service stops.</param>
    protected virtual ValueTask OnErrorAsync(Exception exception, ConsumeResult<TKey, TValue>? result, CancellationToken cancellationToken)
    {
        LogProcessingError(exception, result?.Topic);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Determines whether an unhandled failed message is redelivered, preserved for a later service
    /// instance, or explicitly discarded. Called after configured in-place retries and durable
    /// retry-topic or dead-letter routing cannot handle the message. The default preserves
    /// at-least-once delivery without stopping the service by returning
    /// <see cref="MessageFailureDisposition.Redeliver"/>.
    /// </summary>
    /// <remarks>
    /// Returning <see cref="MessageFailureDisposition.Redeliver"/> keeps the service running: the
    /// record's partition is sought back to the failed offset and paused for
    /// <see cref="KafkaConsumerServiceOptions.PollRetryBackoff"/>, doubled for each consecutive
    /// redelivery of the same offset up to <see cref="KafkaConsumerServiceOptions.MaxPollRetryBackoff"/>,
    /// while other partitions continue. The offset stays uncommitted until processing succeeds, so a
    /// record that always fails holds its partition until it is routed, discarded, or fixed.
    /// Returning <see cref="MessageFailureDisposition.Retry"/> exits the consume loop, faults the
    /// service, and leaves the record uncommitted for redelivery after restart or rebalance; under the
    /// generic host's default exception behavior this stops the host. Returning
    /// <see cref="MessageFailureDisposition.Discard"/> acknowledges the failed record and allows the
    /// service to continue.
    /// </remarks>
    protected virtual ValueTask<MessageFailureDisposition> GetFailureDispositionAsync(
        MessageFailureContext<TKey, TValue> context,
        CancellationToken cancellationToken)
    {
        return new(MessageFailureDisposition.Redeliver);
    }

    /// <summary>
    /// Called when routing a message to the dead letter queue fails.
    /// Override to implement custom failure handling (e.g., metrics, alerts).
    /// Default implementation logs the error.
    /// </summary>
    /// <remarks>
    /// When the record could not be deserialized, the key and value of <paramref name="result"/> are
    /// the types' default values.
    /// </remarks>
    protected virtual ValueTask OnDeadLetterRoutingFailedAsync(
        Exception exception, ConsumeResult<TKey, TValue> result, CancellationToken cancellationToken)
    {
        LogDeadLetterRoutingFailed(exception, result.Topic, result.Partition, result.Offset);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Called when routing a message to a retry topic fails.
    /// Override to implement custom failure handling (e.g., metrics, alerts).
    /// Default implementation logs the error.
    /// </summary>
    protected virtual ValueTask OnRetryTopicRoutingFailedAsync(
        Exception exception, ConsumeResult<TKey, TValue> result, CancellationToken cancellationToken)
    {
        LogRetryTopicRoutingFailed(exception, result.Topic, result.Partition, result.Offset);
        return ValueTask.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ValidateRetrySafeOffsetConfiguration();

        // Enable raw byte capture and create DLQ producer if configured
        if (_deadLetterOptions is not null && _consumer is IRawRecordAccessor rawAccessor)
        {
            rawAccessor.EnableRawRecordTracking();
            _dlqProducer = BuildDlqProducer();
        }
        else if (_deadLetterOptions is not null)
        {
            LogDeadLetterRoutingUnavailable(_consumer.GetType().Name);
        }

        // Retry-topic delays and Redeliver dispositions pause partitions; revocation cancels them.
        using IDisposable? postponementRebalanceRegistration = _consumer is IConsumerRebalanceEventSource eventSource
            ? eventSource.RegisterRuntimeRebalanceListener(new PostponementRebalanceListener(this))
            : null;

        // Failures outside record processing leave no record in doubt, so restarting them cannot
        // commit away unprocessed work. A transient failure (see ServiceRestartPolicy), such as a
        // broker, topic, or ACL that is not ready yet, delays this consumer instead of faulting the host.
        string[] subscriptionTopics = BuildSubscriptionTopics();
        int restartAttempt = 0;
        while (true)
        {
            try
            {
                await InitializeClientsAsync(stoppingToken).ConfigureAwait(false);
                _consumerInitialized = true;
                // Subscribe once. Restarting the consume loop keeps the existing subscription.
                _consumer.Subscribe(subscriptionTopics);
                ReportRecovery();
                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                LogConsumerServiceStopping();
                return;
            }
            catch (Exception ex) when (ServiceRestartPolicy.CanRestartAfter(ex))
            {
                if (!await DelayBeforeRestartAsync(ex, ++restartAttempt, stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                LogConsumerServiceFailed(ex);
                throw;
            }
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            string topics = string.Join(", ", subscriptionTopics);
            LogStartedConsuming(topics);
        }

        while (true)
        {
            try
            {
                try
                {
                    await foreach (ConsumeResult<TKey, TValue> result in _consumer.ConsumeAsync(stoppingToken).ConfigureAwait(false))
                    {
                        // One int compare per record; recovery is reported once per failure episode.
                        if (restartAttempt != 0)
                        {
                            restartAttempt = 0;
                            ReportRecovery();
                        }

                        // Keep this catch in the long-lived loop state machine. An async helper would
                        // allocate its own state-machine box whenever ProcessAsync suspends.
                        try
                        {
                            await ProcessWithRetriesAsync(result, stoppingToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            _hasInDoubtFailedRecord = true;
                            throw;
                        }
                    }

                    return;
                }
                // In doubt: the exception came from processing a delivered record, not from reading one.
                catch (RecordDeserializationException ex) when (!_hasInDoubtFailedRecord && CanDeadLetterUndeserializableRecord(ex))
                {
                    await DeadLetterUndeserializableRecordAsync(ex, stoppingToken).ConfigureAwait(false);
                    restartAttempt = 0;
                    ReportRecovery();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                LogConsumerServiceStopping();
                return;
            }
            // A new ConsumeAsync stream proves the last delivered record processed. Never
            // restart after a processing failure: that record must stay uncommitted.
            catch (Exception ex) when (!_hasInDoubtFailedRecord && ServiceRestartPolicy.CanRestartPollAfter(ex))
            {
                if (!await DelayBeforeRestartAsync(ex, ++restartAttempt, stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                LogConsumerServiceFailed(ex);
                throw;
            }
        }
    }

    private async Task InitializeClientsAsync(CancellationToken stoppingToken)
    {
        if (_dlqProducer is null)
        {
            await _consumer.InitializeAsync(stoppingToken).ConfigureAwait(false);
            return;
        }

        // Independent broker round-trips; initialize concurrently. If both fail, surface
        // the AggregateException so neither root cause is silently dropped. Both clients
        // return immediately once initialized, so a restart repeats only the failed work.
        var initialization = Task.WhenAll(
            _dlqProducer.InitializeAsync(stoppingToken).AsTask(),
            _consumer.InitializeAsync(stoppingToken).AsTask());
        try
        {
            await initialization.ConfigureAwait(false);
        }
        catch when (initialization.Exception?.InnerExceptions.Count > 1)
        {
            throw initialization.Exception;
        }
    }

    /// <summary>Waits before a restart. Returns false when shutdown cancels the wait.</summary>
    private async ValueTask<bool> DelayBeforeRestartAsync(
        Exception exception, int restartAttempt, CancellationToken stoppingToken)
    {
        TimeSpan delay = ServiceRestartPolicy.GetDelay(
            _serviceOptions.PollRetryBackoff,
            _serviceOptions.MaxPollRetryBackoff,
            restartAttempt);
        ReportRestartFailure(exception, restartAttempt, delay);
        try
        {
            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogConsumerServiceStopping();
            return false;
        }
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
            LogConsumerServiceRestarting(exception, report.Level, restartAttempt, delay, RestartFailureTracker.SummaryInterval);
            return;
        }

        if (!_logger.IsEnabled(report.Level))
        {
            return;
        }

        string exceptionType = exception.GetType().Name;
        if (report.Kind == RestartFailureReportKind.Summary)
        {
            LogConsumerServiceStillFailing(
                report.Level, exceptionType, exception.Message, report.FailureCount, report.Elapsed, restartAttempt, delay);
        }
        else
        {
            LogConsumerServiceRestartRepeated(exceptionType, exception.Message, report.FailureCount, restartAttempt, delay);
        }
    }

    private void ReportRecovery()
    {
        if (_restartFailures.TryRecover(out int failureCount, out TimeSpan elapsed))
        {
            LogConsumerServiceRecovered(failureCount, elapsed);
        }
    }

    private void ValidateRetrySafeOffsetConfiguration()
    {
        if (_consumer is IConsumerOffsetStoreTimingConfiguration timingConfiguration)
        {
            if (timingConfiguration is
                {
                    OffsetCommitMode: OffsetCommitMode.Auto,
                    EnableAutoOffsetStore: true,
                    HasConsumerGroup: true,
                    StoresOffsetsOnDelivery: true
                })
            {
                throw new InvalidOperationException(
                    $"{nameof(KafkaConsumerService<TKey, TValue>)} requires " +
                    $"{nameof(OffsetStoreTiming)}.{nameof(OffsetStoreTiming.AfterProcessing)} because its default " +
                    $"{nameof(MessageFailureDisposition)}.{nameof(MessageFailureDisposition.Redeliver)} must leave failed " +
                    "records uncommitted. Remove WithAtMostOnceProcessing() or use a custom hosted service that " +
                    "explicitly accepts at-most-once failure semantics.");
            }

            return;
        }

        if (_consumer is IConsumerCommitConfiguration commitConfiguration &&
            (commitConfiguration.OffsetCommitMode != OffsetCommitMode.Auto ||
             !commitConfiguration.EnableAutoOffsetStore ||
             !commitConfiguration.HasConsumerGroup))
        {
            return;
        }

        throw new InvalidOperationException(
            $"{nameof(KafkaConsumerService<TKey, TValue>)} cannot verify retry-safe offset staging because the " +
            $"consumer does not implement {nameof(IConsumerOffsetStoreTimingConfiguration)}. Consumer wrappers " +
            "must expose this capability so on-delivery staging cannot commit failed records away.");
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        LogStoppingConsumerService();

        // The drain covers what is fetched now, not what arrives while the current handler ends.
        if (_serviceOptions.DrainOnShutdown)
        {
            _fetchControl?.StopFetching();
        }

        // Then cancel ExecuteAsync to stop the normal consume loop
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // Stopped before initialization succeeded: nothing was consumed, so there is nothing
        // to drain or commit, and both would fail against an uninitialized consumer.
        if (!_consumerInitialized)
        {
            return;
        }

        // The base stop also returns when the caller's stop token expires while the consume loop
        // still runs, for example inside a handler that ignores cancellation. That record is
        // unfinished, not processed: treat it as in doubt, and do not pull from the consumer
        // concurrently with the loop's own enumeration.
        bool processingLoopActive = ExecuteTask is { IsCompleted: false };
        if (processingLoopActive)
        {
            LogStopWaitExpiredWithActiveProcessing();
        }

        // Then drain any remaining buffered messages — unless the consume loop stopped with an
        // in-doubt record: draining pulls from the consumer, which would prove that record
        // processed and let the final commit discard it without a durable DLQ copy.
        if (_serviceOptions.DrainOnShutdown)
        {
            if (_hasInDoubtFailedRecord || processingLoopActive)
            {
                LogDrainSkippedForInDoubtRecord();
            }
            else
            {
                await DrainBufferedMessagesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // Final offset commit before disposal. An explicit CommitAsync vouches for the in-doubt
        // record still being handled whenever the consumer stages positions itself: under auto
        // commit mode the commit flushes the consumed position, and under manual commit mode
        // with automatic offset storage the delivered record's offset is already stored
        // (verified against a real broker: the interrupted record's offset gets committed).
        // In those configurations skip the commit — proven offsets still commit via the
        // consumer's close path under auto mode, and redelivery-with-duplicates always beats
        // committing away a record without its work or dead-letter copy. Only strict manual
        // mode (Manual + WithAutoOffsetStore(false)) commits exactly what the application
        // stored, so the commit must run there — the close path has no manual-mode fallback
        // and skipping would lose every explicitly stored offset.
        bool commitWouldVouchForInDoubtRecord =
            _consumer is not IConsumerCommitConfiguration commitConfiguration
            || commitConfiguration.OffsetCommitMode == OffsetCommitMode.Auto
            || commitConfiguration.EnableAutoOffsetStore;
        if ((_hasInDoubtFailedRecord || processingLoopActive) && commitWouldVouchForInDoubtRecord)
        {
            LogFinalCommitSkippedForInDoubtRecord();
            return;
        }

        try
        {
            await _consumer.CommitAsync(cancellationToken).ConfigureAwait(false);
            LogFinalOffsetCommitSucceeded();
        }
        catch (Exception ex)
        {
            LogCommitOffsetsFailed(ex);
        }
    }

    private async Task DrainBufferedMessagesAsync(CancellationToken cancellationToken)
    {
        LogDrainingBufferedMessages();

        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drainCts.CancelAfter(_serviceOptions.ShutdownTimeout);
        int drainedCount = 0;

        try
        {
            // Again: a consume loop that restarted during the stop resumed fetching.
            _fetchControl?.StopFetching();

            // Fetching has stopped, so ConsumeOneAsync returns null once the buffer is empty. The
            // timeout bounds a poll that waits for a rebalance, and is the only end of the drain for
            // a consumer without fetch control (a wrapper).
            while (!drainCts.Token.IsCancellationRequested)
            {
                ConsumeResult<TKey, TValue>? result;
                try
                {
                    result = await _consumer.ConsumeOneAsync(
                        TimeSpan.FromMilliseconds(100),
                        drainCts.Token).ConfigureAwait(false);
                }
                catch (RecordDeserializationException ex) when (CanDeadLetterUndeserializableRecord(ex))
                {
                    await DeadLetterUndeserializableRecordAsync(ex, drainCts.Token).ConfigureAwait(false);
                    drainedCount++;
                    continue;
                }
                // Only a failure to read a record can repeat the cause the consume loop already
                // reported (see ReportRestartFailure); processing and hook failures are new.
                catch (Exception ex) when (ex is not OperationCanceledException && _restartFailures.IsCurrentCause(ex))
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        string exceptionType = ex.GetType().Name;
                        LogDrainStoppedByReportedFailure(exceptionType, ex.Message);
                    }

                    return;
                }

                if (result is null)
                {
                    // Buffer is empty, draining complete
                    break;
                }

                drainedCount++;
                // Keep this catch in the long-lived drain state machine for the same reason as
                // the main consume loop: an async helper would allocate once per drained record.
                try
                {
                    await ProcessWithRetriesAsync(result.Value, drainCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    _hasInDoubtFailedRecord = true;
                    throw;
                }

                LogDrainProgress(drainedCount);
            }

            LogDrainCompleted(drainedCount);
        }
        catch (OperationCanceledException) when (drainCts.Token.IsCancellationRequested)
        {
            LogDrainTimedOut(_serviceOptions.ShutdownTimeout, drainedCount);
        }
        catch (Exception ex)
        {
            LogDrainFailed(ex);
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) == 0)
        {
            try
            {
                DisposeAsyncCore().AsTask().GetAwaiter().GetResult();
            }
            finally
            {
                base.Dispose();
                GC.SuppressFinalize(this);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        try
        {
            await DisposeAsyncCore().ConfigureAwait(false);
        }
        finally
        {
            base.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    private async ValueTask DisposeAsyncCore()
    {
        await WaitForProcessingLoopAsync().ConfigureAwait(false);

        // Flush and dispose DLQ producer
        if (_dlqProducer is not null)
        {
            try
            {
                await _dlqProducer.FlushAsync().AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogDlqProducerFlushError(ex);
            }

            try
            {
                await _dlqProducer.DisposeAsync().AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogDlqProducerDisposalError(ex);
            }
        }

        try
        {
            await _consumer.DisposeAsync().AsTask()
                .WaitAsync(_serviceOptions.ShutdownTimeout)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogConsumerDisposalTimedOut(_serviceOptions.ShutdownTimeout);
        }
        catch (Exception ex)
        {
            LogConsumerDisposalError(ex);
        }
    }

    /// <summary>
    /// Waits, up to <see cref="KafkaConsumerServiceOptions.ShutdownTimeout"/>, for the consume loop
    /// to end before the clients it uses are disposed.
    /// </summary>
    private async ValueTask WaitForProcessingLoopAsync()
    {
        if (ExecuteTask is not { IsCompleted: false } executeTask)
        {
            return;
        }

        // Disposal can follow a stop whose wait expired, or run without a stop. Cancel the loop
        // (BackgroundService.Dispose only cancels the stopping token) so a cooperative handler ends.
        base.Dispose();
        try
        {
            await executeTask.WaitAsync(_serviceOptions.ShutdownTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!executeTask.IsCompleted)
        {
            LogProcessingLoopStillActiveAtDisposal(_serviceOptions.ShutdownTimeout);
        }
        catch (Exception)
        {
            // The loop's own failure: the host observes it through ExecuteTask.
        }
    }

    /// <summary>Processes one record through local retries and durable failure routing.</summary>
    internal async ValueTask ProcessWithRetriesAsync(
        ConsumeResult<TKey, TValue> result, CancellationToken stoppingToken)
    {
        // Topic membership, not a header, identifies a retry record. Retry headers on any other
        // record (a replayed retry or DLQ copy, or a producer-supplied value) control nothing.
        int previousFailureCount = 0;
        if (TryGetRetrySourceTopic(result.Topic, out _))
        {
            if (PostponeRetryTopicMessageIfNeeded(result, stoppingToken))
            {
                return;
            }

            previousFailureCount = RetryTopicHeaders.GetFailureCount(result.Headers);
        }

        byte[]? rawKey = null;
        byte[]? rawValue = null;

        int maxAttemptsWithoutPolicy = _retryTopicOptions?.IsEnabled == true ? 1 : _deadLetterOptions?.MaxFailures ?? 1;
        int attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                await ProcessAsync(result, stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                CaptureRawBytesOnFirstFailure(attempt, ref rawKey, ref rawValue);

                await OnErrorAsync(ex, result, stoppingToken).ConfigureAwait(false);

                TimeSpan? delay = _retryPolicy?.GetNextDelay(attempt, ex);
                if (delay is not null)
                {
                    // Stop retrying a record whose partition this member no longer owns: its next
                    // owner processes it too. The backoff ends early when the partition is revoked.
                    if (!await WaitForRetryBackoffAsync(result, delay.Value, stoppingToken).ConfigureAwait(false)
                        || AbandonIfOwnershipChanged(result))
                    {
                        return;
                    }

                    continue;
                }

                if (await RouteFailedRecordAsync(
                        result,
                        ex,
                        rawKey,
                        rawValue,
                        previousFailureCount,
                        attempt,
                        maxAttemptsWithoutPolicy,
                        stoppingToken)
                    .ConfigureAwait(false))
                {
                    continue;
                }

                return;
            }
        }
    }

    /// <summary>
    /// Routes a record whose local retries are spent to its retry topic or dead-letter topic, or
    /// resolves it as unhandled. Returns true when the caller should process the record again.
    /// </summary>
    /// <remarks>
    /// Kept out of <see cref="ProcessWithRetriesAsync"/> so that the routing locals, including the
    /// sanitized record copy, are not hoisted into the per-record state machine, which every
    /// suspending handler boxes.
    /// </remarks>
    private async ValueTask<bool> RouteFailedRecordAsync(
        ConsumeResult<TKey, TValue> result,
        Exception ex,
        byte[]? rawKey,
        byte[]? rawValue,
        int previousFailureCount,
        int attempt,
        int maxAttemptsWithoutPolicy,
        CancellationToken stoppingToken)
    {
        int deadLetterFailureCount = (int)Math.Min((long)previousFailureCount + attempt, int.MaxValue);
        int retryTopicFailureCount = GetNextRetryTopicFailureCount(previousFailureCount);
        TryGetRetrySourceTopic(result.Topic, out string? retrySourceTopic);
        // Hooks and dispositions keep the original record; routing decisions and the
        // headers of routed copies see only retry metadata this service can vouch for.
        ConsumeResult<TKey, TValue> routingResult = _dlqProducer is null && _deadLetterPolicy is null
            ? result
            : CreateRoutingResult(result, retrySourceTopic);
        string sourceTopic = retrySourceTopic ?? result.Topic;
        RetryTopicRouteOutcome retryTopicOutcome = await TryRouteToRetryTopicAsync(
                result,
                routingResult,
                sourceTopic,
                rawKey,
                rawValue,
                retryTopicFailureCount,
                stoppingToken)
            .ConfigureAwait(false);
        if (retryTopicOutcome.Result == RetryTopicRouteResult.Routed)
        {
            StoreResolvedOffsetIfRequired(result);
            return false;
        }

        if (retryTopicOutcome.Result == RetryTopicRouteResult.OwnershipEnded)
        {
            return false;
        }

        if (ShouldRouteToDeadLetter(routingResult, ex, deadLetterFailureCount, retryTopicOutcome.Result))
        {
            // The partition's next owner routes the record itself; a copy from here
            // would be a duplicate.
            if (AbandonIfOwnershipChanged(result))
            {
                return false;
            }

            Exception? deadLetterException = await RouteToDeadLetterAsync(
                    result,
                    routingResult,
                    sourceTopic,
                    ex,
                    rawKey,
                    rawValue,
                    deadLetterFailureCount,
                    stoppingToken)
                .ConfigureAwait(false);
            if (deadLetterException is null)
            {
                StoreResolvedOffsetIfRequired(result);
                return false;
            }

            if (await ApplyFailureDispositionAsync(
                    result,
                    ex,
                    attempt,
                    deadLetterFailureCount,
                    MessageFailureStage.DeadLetterRouting,
                    deadLetterException,
                    stoppingToken)
                .ConfigureAwait(false))
            {
                StoreResolvedOffsetIfRequired(result);
            }

            return false;
        }

        if (_retryPolicy is null && attempt < maxAttemptsWithoutPolicy)
        {
            return !AbandonIfOwnershipChanged(result);
        }

        if (await ApplyFailureDispositionAsync(
                result,
                ex,
                attempt,
                deadLetterFailureCount,
                retryTopicOutcome.Result == RetryTopicRouteResult.Failed
                    ? MessageFailureStage.RetryTopicRouting
                    : MessageFailureStage.Processing,
                retryTopicOutcome.RoutingException,
                stoppingToken)
            .ConfigureAwait(false))
        {
            StoreResolvedOffsetIfRequired(result);
        }

        return false;
    }

    /// <summary>
    /// Whether a record that could not be read goes to the dead-letter topic. A failure that the
    /// record did not cause (see <see cref="DeserializationFailure"/>) is a polling failure instead:
    /// it would otherwise move every readable record there.
    /// </summary>
    private bool CanDeadLetterUndeserializableRecord(RecordDeserializationException exception)
    {
        return _dlqProducer is not null
            && _deadLetterPolicy is not null
            && DeserializationFailure.IsCausedByRecord(exception);
    }

    /// <summary>
    /// Routes a record that its deserializer rejected to the dead-letter topic at the first failure,
    /// since the same bytes fail again, and moves the partition past it. The consumer has rewound the
    /// partition to the record, so until then it is neither skipped nor committed. Failure path only.
    /// </summary>
    private async ValueTask DeadLetterUndeserializableRecordAsync(
        RecordDeserializationException exception, CancellationToken cancellationToken)
    {
        try
        {
            var result = ConsumeResult<TKey, TValue>.CreateUndeserialized(exception);
            // Read before the hooks, which can seek.
            long? failedPosition = _recordOwnership is null
                ? _consumer.Positions.GetPosition(exception.TopicPartition)
                : null;

            // No result: an override could not tell its default key and value from deserialized ones.
            await OnErrorAsync(exception, result: null, cancellationToken).ConfigureAwait(false);

            // The partition's next owner routes the record itself; a copy from here would be a duplicate.
            if (AbandonIfOwnershipChanged(result))
            {
                return;
            }

            int previousFailureCount = TryGetRetrySourceTopic(result.Topic, out string? retrySourceTopic)
                ? RetryTopicHeaders.GetFailureCount(result.Headers)
                : 0;
            int failureCount = GetNextRetryTopicFailureCount(previousFailureCount);
            Exception? deadLetterException = await RouteToDeadLetterAsync(
                    result,
                    CreateRoutingResult(result, retrySourceTopic),
                    retrySourceTopic ?? result.Topic,
                    exception,
                    exception.KeyData,
                    exception.ValueData,
                    failureCount,
                    cancellationToken)
                .ConfigureAwait(false);
            if (deadLetterException is null
                || await ApplyFailureDispositionAsync(
                        result,
                        exception,
                        attemptNumber: 1,
                        failureCount,
                        MessageFailureStage.DeadLetterRouting,
                        deadLetterException,
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                SkipUndeserializableRecord(result, failedPosition);
            }
        }
        catch
        {
            _hasInDoubtFailedRecord = true;
            throw;
        }
    }

    /// <summary>
    /// Moves the partition past a resolved record that was never delivered, and stages its offset for
    /// the next commit. If the application moved the partition meanwhile, its position is kept and
    /// nothing is staged: a commit past the record would skip the replay it asked for.
    /// </summary>
    /// <param name="result">The resolved record.</param>
    /// <param name="failedPosition">The partition's position when the record failed, for a consumer
    /// that cannot check position and ownership in one step.</param>
    private void SkipUndeserializableRecord(ConsumeResult<TKey, TValue> result, long? failedPosition)
    {
        RecordOwnership ownership;
        if (_recordOwnership is { } recordOwnership)
        {
            ownership = recordOwnership.SkipIfOwned(in result);
        }
        else
        {
            ownership = GetOwnership(result);
            if (ownership == RecordOwnership.Owned
                && _consumer.Positions.GetPosition(new TopicPartition(result.Topic, result.Partition)) == failedPosition)
            {
                _consumer.Positions.Seek(new TopicPartitionOffset(
                    result.Topic, result.Partition, checked(result.Offset + 1), result.LeaderEpoch ?? -1));
                StoreResolvedOffsetIfRequired(result);
            }
        }

        if (ownership != RecordOwnership.Owned)
        {
            LogResolvedOffsetNotStoredForRevokedPartition(result.Topic, result.Partition, result.Offset);
        }
    }

    /// <summary>
    /// Applies the failure disposition. Returns true for <see cref="MessageFailureDisposition.Discard"/>,
    /// when the caller moves past the record, and throws for <see cref="MessageFailureDisposition.Retry"/>.
    /// </summary>
    private async ValueTask<bool> ApplyFailureDispositionAsync(
        ConsumeResult<TKey, TValue> result,
        Exception processingException,
        int attemptNumber,
        int failureCount,
        MessageFailureStage stage,
        Exception? routingException,
        CancellationToken cancellationToken)
    {
        var context = new MessageFailureContext<TKey, TValue>(
            result,
            processingException,
            attemptNumber,
            failureCount,
            stage,
            routingException);
        MessageFailureDisposition disposition = await GetFailureDispositionAsync(context, cancellationToken).ConfigureAwait(false);

        if (disposition == MessageFailureDisposition.Discard)
        {
            LogMessageDiscarded(result.Topic, result.Partition, result.Offset, failureCount, stage);
            return true;
        }

        if (disposition == MessageFailureDisposition.Redeliver)
        {
            RedeliverAfterBackoff(result, stage, cancellationToken);
            return false;
        }

        if (disposition == MessageFailureDisposition.Retry)
        {
            ExceptionDispatchInfo.Capture(routingException ?? processingException).Throw();
        }

        throw new InvalidOperationException($"Unsupported message failure disposition: {disposition}.");
    }

    private void StoreResolvedOffsetIfRequired(ConsumeResult<TKey, TValue> result)
    {
        // Framework-resolved records never return to application code. In strict manual-store
        // mode, stage them explicitly so the next commit makes the resolution
        // durable and does not route or discard the same record again after restart.
        if (_consumer is IConsumerCommitConfiguration
            {
                EnableAutoOffsetStore: false,
                HasConsumerGroup: true
            })
        {
            // Once the partition's revocation is pending or done, the revocation commit has run
            // or is running: an offset stored now would be committed after it, over the progress
            // of the partition's next owner. Routing checked ownership before producing, but a
            // revocation can land while the copy is produced: the offset is then not stored, the
            // next owner redelivers the record, and a second DLQ/retry copy is possible
            // (at-least-once). The consumer applies the same check to the store itself, so a
            // revocation between this check and the store is ignored too.
            if (GetOwnership(result) != RecordOwnership.Owned)
            {
                LogResolvedOffsetNotStoredForRevokedPartition(result.Topic, result.Partition, result.Offset);
                return;
            }

            _consumer.StoreOffset(result);
        }
    }

    /// <summary>
    /// The one ownership predicate of every failure path (retry, backoff, postponement, routing,
    /// offset storage): whether the member still owns the record's partition under the ownership
    /// the record was fetched in. The consumer decides it from the record's fetch generation and
    /// its own assignment state, so a revocation or reassignment at any point after the fetch,
    /// including before processing started, is seen. Failure paths only.
    /// </summary>
    /// <remarks>
    /// A consumer the service cannot ask (an application's decorator around a Dekaf consumer, or
    /// another implementation) is judged by its public <see cref="IKafkaConsumer{TKey,TValue}.Assignment"/>
    /// only: a partition missing from it has Ended. Such a consumer gets no RevocationPending and
    /// no detection of a partition revoked and assigned back. Offset storage and commits stay
    /// protected by the wrapped Dekaf consumer itself, which checks the record's ownership in
    /// StoreOffset and commits only owned partitions with the epoch ownership was decided under.
    /// </remarks>
    // Deterministic test seam: runs after a failure path checked ownership and before it acts on it.
    internal static Action<object>? AfterOwnershipCheckedForTest;

    private RecordOwnership GetOwnership(in ConsumeResult<TKey, TValue> result)
    {
        if (_recordOwnership is { } recordOwnership)
        {
            return recordOwnership.GetRecordOwnership(in result);
        }

        return _consumer.Assignment is { } assignment
               && !AssignmentContains(assignment, new TopicPartition(result.Topic, result.Partition))
            ? RecordOwnership.Ended
            : RecordOwnership.Owned;
    }

    /// <summary>
    /// Asks the assignment itself: before .NET 9 it is typed as a read-only collection, whose
    /// LINQ <c>Contains</c> would enumerate it rather than use a set's own lookup.
    /// </summary>
    private static bool AssignmentContains(IEnumerable<TopicPartition> assignment, TopicPartition partition)
    {
        return assignment switch
        {
            IReadOnlySet<TopicPartition> set => set.Contains(partition),
            ICollection<TopicPartition> collection => collection.Contains(partition),
            _ => assignment.Contains(partition)
        };
    }

    /// <summary>
    /// Ends the in-flight record's local handling when its partition was revoked, lost or
    /// reassigned since it arrived: no further attempt and no DLQ or retry-topic copy, since the
    /// partition's next owner processes the record again. The record stays uncommitted: while
    /// the consumer has not yet synchronized a revocation the member still owns the position, so
    /// it is rewound to the record. The handler invocation that failed is not affected.
    /// Failure paths only.
    /// </summary>
    private bool AbandonIfOwnershipChanged(ConsumeResult<TKey, TValue> result)
    {
        RecordOwnership ownership = GetOwnership(result);
        AfterOwnershipCheckedForTest?.Invoke(this);
        switch (ownership)
        {
            case RecordOwnership.Owned:
                return false;
            case RecordOwnership.RevocationPending:
                lock (_postponementsLock)
                {
                    RewindForPendingRevocation(result);
                }

                break;
        }

        LogProcessingAbandonedForRevokedPartition(result.Topic, result.Partition, result.Offset);
        return true;
    }

    /// <summary>
    /// The member owns the partition until the consumer synchronizes the revocation, which drops
    /// the pause and position: rewind so nothing commits past the record meanwhile. Called
    /// under <see cref="_postponementsLock"/>.
    /// </summary>
    private void RewindForPendingRevocation(ConsumeResult<TKey, TValue> result)
    {
        TryRewind(result, result.Offset, result.LeaderEpoch ?? -1, whileRevocationPending: true);
    }

    /// <summary>
    /// Pauses the record's partition and seeks it to <paramref name="offset"/> if the record's
    /// ownership allows it. A Dekaf consumer checks and applies in one step, so a rebalance cannot
    /// fall between them; for another consumer the pause is undone when the partition left its
    /// assignment meanwhile. Returns whether the rewind stands. Failure paths only.
    /// </summary>
    private bool TryRewind(
        ConsumeResult<TKey, TValue> result,
        long offset,
        int leaderEpoch,
        bool whileRevocationPending)
    {
        if (_recordOwnership is { } recordOwnership)
        {
            RecordOwnership ownership = recordOwnership.RewindIfOwned(
                in result,
                new TopicPartitionOffset(result.Topic, result.Partition, offset, leaderEpoch),
                whileRevocationPending);
            return ownership == RecordOwnership.Owned
                   || ownership == RecordOwnership.RevocationPending && whileRevocationPending;
        }

        PauseAndSeek(new TopicPartition(result.Topic, result.Partition), offset, leaderEpoch);
        return !UndoPauseIfOwnershipEndedDuringPauseAndSeek(result);
    }

    /// <summary>
    /// Waits out a local retry backoff. Returns false, without waiting the rest of the delay,
    /// when the record's partition is revoked, lost or reassigned before or during the backoff;
    /// the record is then abandoned as in <see cref="AbandonIfOwnershipChanged"/>. Shutdown
    /// still throws. Failure path only.
    /// </summary>
    private async ValueTask<bool> WaitForRetryBackoffAsync(
        ConsumeResult<TKey, TValue> result, TimeSpan delay, CancellationToken stoppingToken)
    {
        if (AbandonIfOwnershipChanged(result))
        {
            return false;
        }

        // Completed by the rebalance callback; continuations never run on its thread.
        var ownershipChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partition = new TopicPartition(result.Topic, result.Partition);
        lock (_postponementsLock)
        {
            // A callback between the check above and this registration cannot wake the backoff.
            if (GetOwnership(result) != RecordOwnership.Owned)
            {
                ownershipChanged.TrySetResult();
            }

            _retryBackoff = new RetryBackoff(partition, ownershipChanged);
        }

        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            var backoff = Task.Delay(delay, delayCancellation.Token);
            if (await Task.WhenAny(backoff, ownershipChanged.Task).ConfigureAwait(false) == backoff)
            {
                // Throws when shutdown cancelled the backoff.
                await backoff.ConfigureAwait(false);
                return true;
            }

            // Stops the timer; nothing awaits the cancelled delay.
            delayCancellation.Cancel();
        }
        finally
        {
            lock (_postponementsLock)
            {
                _retryBackoff = null;
            }
        }

        return !AbandonIfOwnershipChanged(result);
    }

    private static int GetNextRetryTopicFailureCount(int previousFailureCount)
    {
        return previousFailureCount == int.MaxValue ? int.MaxValue : previousFailureCount + 1;
    }

    /// <summary>
    /// Sends a DLQ or retry-topic copy, awaiting broker acknowledgment when
    /// <see cref="DeadLetterOptions.AwaitDelivery"/> is enabled (the default).
    /// </summary>
    private async ValueTask SendRoutedMessageAsync(
        ProducerMessage<byte[]?, byte[]?> message, CancellationToken cancellationToken)
    {
        if (_deadLetterOptions!.AwaitDelivery)
        {
            await _dlqProducer!.ProduceAsync(message, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _dlqProducer!.FireAsync(message).ConfigureAwait(false);
        }
    }

    private bool ShouldRouteToDeadLetter(
        ConsumeResult<TKey, TValue> result,
        Exception exception,
        int failureCount,
        RetryTopicRouteResult retryTopicResult)
    {
        if (_deadLetterPolicy is null)
        {
            return false;
        }

        return retryTopicResult == RetryTopicRouteResult.Exhausted ||
            _deadLetterPolicy.ShouldDeadLetter(result, exception, failureCount);
    }

    private string[] BuildSubscriptionTopics()
    {
        string[] sourceTopics = Topics.ToArray();
        if (_retryTopicOptions?.IsEnabled != true)
        {
            return sourceTopics;
        }

        var explicitTopics = new HashSet<string>(sourceTopics, StringComparer.Ordinal);
        var topics = new HashSet<string>(sourceTopics, StringComparer.Ordinal);
        var retrySourceTopics = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string sourceTopic in sourceTopics)
        {
            foreach (string retryTopic in _retryTopicOptions.GetRetryTopics(sourceTopic))
            {
                topics.Add(retryTopic);
                // Explicit source topics never inherit retry-control semantics from their names.
                if (explicitTopics.Contains(retryTopic))
                {
                    continue;
                }

                if (retrySourceTopics.TryGetValue(retryTopic, out string? existingSource) &&
                    !string.Equals(existingSource, sourceTopic, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Retry topic '{retryTopic}' belongs to multiple source topics.");
                }

                retrySourceTopics[retryTopic] = sourceTopic;
            }
        }

        _retrySourceTopics = retrySourceTopics;
        return topics.ToArray();
    }

    /// <summary>
    /// Resolves the configured source topic of a subscribed retry topic. Returns false for every
    /// other topic, including all topics when retry topics are disabled.
    /// </summary>
    private bool TryGetRetrySourceTopic(string topic, [NotNullWhen(true)] out string? sourceTopic)
    {
        if (_retryTopicOptions?.IsEnabled != true)
        {
            sourceTopic = null;
            return false;
        }

        // ExecuteAsync builds the map before the first record; this covers direct processing.
        if (_retrySourceTopics is null)
        {
            BuildSubscriptionTopics();
        }

        return _retrySourceTopics!.TryGetValue(topic, out sourceTopic);
    }

    /// <summary>
    /// Copies a failed record for routing. Drops the retry-control headers of a record that did
    /// not come from a retry topic, and names a retry record's source from the topic mapping.
    /// Application headers are preserved. Failure path only.
    /// </summary>
    private static ConsumeResult<TKey, TValue> CreateRoutingResult(
        ConsumeResult<TKey, TValue> result, string? retrySourceTopic)
    {
        // Hoisted: each Headers access on the readonly struct constructs a new lazy wrapper.
        IReadOnlyList<Serialization.Header> originalHeaders = result.Headers;
        var headers = new Dekaf.Serialization.Headers(originalHeaders.Count + 1);
        for (int index = 0; index < originalHeaders.Count; index++)
        {
            Serialization.Header header = originalHeaders[index];
            if (header.Key == RetryTopicHeaders.SourceTopicKey || (retrySourceTopic is null && header.Key is
                RetryTopicHeaders.SourcePartitionKey or RetryTopicHeaders.SourceOffsetKey or
                RetryTopicHeaders.FailureCountKey or RetryTopicHeaders.DelayMsKey or RetryTopicHeaders.DueTimestampMsKey))
            {
                continue;
            }

            headers.Add(header);
        }

        if (retrySourceTopic is not null)
        {
            headers.Add(RetryTopicHeaders.SourceTopicKey, retrySourceTopic);
        }

        return new ConsumeResult<TKey, TValue>(
            result.Topic,
            result.Partition,
            result.Offset,
            result.Key,
            result.Value,
            headers,
            result.TimestampMs,
            result.TimestampType,
            result.LeaderEpoch,
            isKeyNull: result.IsKeyNull);
    }

    private bool PostponeRetryTopicMessageIfNeeded(
        ConsumeResult<TKey, TValue> result,
        CancellationToken cancellationToken)
    {
        if (!RetryTopicHeaders.TryGetDueAt(result.Headers, out DateTimeOffset dueAt))
        {
            return false;
        }

        TimeSpan delay = dueAt - DateTimeOffset.UtcNow;
        if (delay <= TimeSpan.Zero)
        {
            return false;
        }

        if (PostponePartition(result, dueAt, delay, cancellationToken))
        {
            LogRetryTopicDelay(result.Topic, result.Partition, result.Offset, delay);
        }

        return true;
    }

    /// <summary>
    /// Rewinds the failed record's partition and pauses it for an exponential backoff. The consume
    /// loop keeps running, and the uncommitted offset makes the record the partition's next delivery.
    /// </summary>
    private void RedeliverAfterBackoff(
        ConsumeResult<TKey, TValue> result,
        MessageFailureStage stage,
        CancellationToken cancellationToken)
    {
        var partition = new TopicPartition(result.Topic, result.Partition);
        int attempt;
        lock (_postponementsLock)
        {
            // One entry per partition: a failure at another offset starts a new backoff sequence.
            attempt = _redeliveries.TryGetValue(partition, out Redelivery previous) && previous.Offset == result.Offset
                ? previous.Attempt == int.MaxValue ? int.MaxValue : previous.Attempt + 1
                : 1;
        }

        TimeSpan delay = ServiceRestartPolicy.GetDelay(
            _serviceOptions.PollRetryBackoff,
            _serviceOptions.MaxPollRetryBackoff,
            attempt);
        // An earlier postponement already covers the partition: this attempt was not scheduled,
        // so it neither counts toward the backoff nor is logged as a redelivery.
        if (!PostponePartition(result, DateTimeOffset.UtcNow + delay, delay, cancellationToken))
        {
            return;
        }

        lock (_postponementsLock)
        {
            PruneUnassignedRedeliveries(partition);
            _redeliveries[partition] = new Redelivery(result.Offset, attempt);
        }

        LogMessageRedelivering(result.Topic, result.Partition, result.Offset, stage, attempt, delay);
    }

    /// <summary>
    /// Revocation normally removes redelivery counts, but a decorated consumer cannot forward
    /// rebalance events. Drop counts for partitions no longer assigned. Failure path only.
    /// </summary>
    private void PruneUnassignedRedeliveries(TopicPartition current)
    {
        if (_redeliveries.Count == 0 || _redeliveries.Count == 1 && _redeliveries.ContainsKey(current))
        {
            return;
        }

        IReadOnlySet<TopicPartition> assignment = _consumer.Assignment;
        if (assignment is null)
        {
            return;
        }

        IReadOnlySet<TopicPartition> assigned = assignment as IReadOnlySet<TopicPartition>
            ?? new HashSet<TopicPartition>(assignment);
        List<TopicPartition>? unassigned = null;
        foreach (TopicPartition partition in _redeliveries.Keys)
        {
            // The current record was just delivered, so its partition is assigned.
            if (partition != current && !assigned.Contains(partition))
            {
                (unassigned ??= []).Add(partition);
            }
        }

        if (unassigned is null)
        {
            return;
        }

        foreach (TopicPartition partition in unassigned)
        {
            _redeliveries.Remove(partition);
        }
    }

    /// <summary>
    /// Pauses the record's partition and seeks it back to the record, resuming after
    /// <paramref name="delay"/>. Returns false when an earlier postponement already covers it;
    /// the partition is then rewound to that postponement's record instead. Also returns false,
    /// without scheduling anything, when the partition was revoked while the record was processed.
    /// </summary>
    private bool PostponePartition(
        ConsumeResult<TKey, TValue> result,
        DateTimeOffset dueAt,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        var partition = new TopicPartition(result.Topic, result.Partition);
        PartitionPostponement postponement;
        lock (_postponementsLock)
        {
            switch (GetOwnership(result))
            {
                case RecordOwnership.Ended:
                    // Pausing or seeking would stage state for a partition another member (or a
                    // newer ownership) consumes: a seek stores the offset for the next commit.
                    // The record is uncommitted, so its next owner delivers it again.
                    LogPostponementSkippedForRevokedPartition(result.Topic, result.Partition, result.Offset);
                    return false;
                case RecordOwnership.RevocationPending:
                    // The revocation callback may already have run, so a postponement recorded
                    // now would outlive it. The member owns the partition until the consumer
                    // synchronizes the revocation, which drops the pause and position: rewind
                    // only, so nothing commits past the record meanwhile.
                    RewindForPendingRevocation(result);
                    LogPostponementSkippedForRevokedPartition(result.Topic, result.Partition, result.Offset);
                    return false;
            }

            postponement = new PartitionPostponement(
                result.Offset, result.LeaderEpoch ?? -1, dueAt, delay, _rebalanceEpoch);
            if (_postponements.TryGetValue(partition, out PartitionPostponement pending)
                && !IsEarlierPartitionPostponement(postponement, pending))
            {
                // A live postponement keeps its partition paused, so this delivery means the
                // partition was resumed elsewhere or a rebalance went unobserved (a decorated
                // consumer cannot forward rebalance events). Returning without a seek would let
                // the loop move past both records; rewind to the earlier one and keep its schedule.
                if (!TryRewind(result, pending.Offset, pending.LeaderEpoch, whileRevocationPending: false))
                {
                    _postponements.Remove(partition);
                }

                return false;
            }

            _postponements[partition] = postponement;
            // Serialize the pause/seek with revocation and delayed resume. None of this runs
            // for ordinary records or retry records whose due time has already passed.
            if (!TryRewind(result, result.Offset, result.LeaderEpoch ?? -1, whileRevocationPending: false))
            {
                _postponements.Remove(partition);
                LogPostponementSkippedForRevokedPartition(result.Topic, result.Partition, result.Offset);
                return false;
            }
        }

        _ = ResumePartitionAfterDelayAsync(partition, postponement, cancellationToken);
        return true;
    }

    private void PauseAndSeek(TopicPartition partition, long offset, int leaderEpoch)
    {
        _consumer.Partitions.Pause(partition);
        _consumer.Positions.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, offset, leaderEpoch));
    }

    /// <summary>
    /// For a consumer the service cannot ask (see <see cref="GetOwnership"/>): the consumer
    /// publishes a revocation's assignment snapshot before it drops the partition's pause state,
    /// so a pause that raced the synchronization is seen here and undone. Without
    /// this, the partition would come back paused if it is assigned to this member again. The
    /// seek's stored offset needs no undo: a group consumer does not commit stored offsets of
    /// partitions it does not own.
    /// </summary>
    private bool UndoPauseIfOwnershipEndedDuringPauseAndSeek(ConsumeResult<TKey, TValue> result)
    {
        if (GetOwnership(result) != RecordOwnership.Ended)
        {
            return false;
        }

        _consumer.Partitions.Resume(new TopicPartition(result.Topic, result.Partition));
        return true;
    }

    /// <summary>
    /// A revocation, loss or new assignment of these partitions: drops the postponements and
    /// redelivery counts of their earlier ownership (a delayed resume must not resume the new
    /// ownership's pause) and ends a pending retry backoff of the in-flight record, whose
    /// ownership the next check then decides. Rebalance callbacks only.
    /// </summary>
    private void OnOwnershipChanged(IEnumerable<TopicPartition> partitions)
    {
        lock (_postponementsLock)
        {
            _rebalanceEpoch++;
            foreach (TopicPartition partition in partitions)
            {
                if (_retryBackoff is { } backoff && backoff.Partition == partition)
                {
                    backoff.OwnershipChanged.TrySetResult();
                }

                _postponements.Remove(partition);
                _redeliveries.Remove(partition);
            }
        }
    }

    private sealed class PostponementRebalanceListener(KafkaConsumerService<TKey, TValue> service) : IRebalanceListener
    {
        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            service.OnOwnershipChanged(partitions);
            return default;
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            service.OnOwnershipChanged(partitions);
            return default;
        }

        public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            service.OnOwnershipChanged(partitions);
            return default;
        }
    }

    private bool TryCompletePartitionPostponement(
        TopicPartition partition,
        PartitionPostponement postponement)
    {
        lock (_postponementsLock)
        {
            if (!_postponements.TryGetValue(partition, out PartitionPostponement pending) ||
                pending != postponement)
            {
                return false;
            }

            _postponements.Remove(partition);
            // Revocation must not run between validating ownership and resuming the partition.
            _consumer.Partitions.Resume(partition);
            return true;
        }
    }

    private static bool IsEarlierPartitionPostponement(
        PartitionPostponement candidate,
        PartitionPostponement pending)
    {
        // Partition order wins over due time; seeking to a later offset can skip an earlier postponed record.
        if (candidate.Offset != pending.Offset)
        {
            return candidate.Offset < pending.Offset;
        }

        return candidate.DueAt < pending.DueAt;
    }

    private async Task ResumePartitionAfterDelayAsync(
        TopicPartition partition,
        PartitionPostponement postponement,
        CancellationToken cancellationToken)
    {
        try
        {
            await DelayUntilDueAsync(postponement.DueAt, cancellationToken).ConfigureAwait(false);
            if (!TryCompletePartitionPostponement(partition, postponement))
            {
                return;
            }

            LogPartitionResumed(partition.Topic, partition.Partition, postponement.Delay);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogPartitionResumeFailed(ex, partition.Topic, partition.Partition);
        }
    }

    private static async Task DelayUntilDueAsync(
        DateTimeOffset dueAt,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan remaining = dueAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            TimeSpan delay = remaining <= s_maxPostponementDelayChunk
                ? remaining
                : s_maxPostponementDelayChunk;

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly record struct PartitionPostponement(
        long Offset,
        int LeaderEpoch,
        DateTimeOffset DueAt,
        TimeSpan Delay,
        long AssignmentEpoch);

    private readonly record struct Redelivery(long Offset, int Attempt);

    private sealed record RetryBackoff(TopicPartition Partition, TaskCompletionSource OwnershipChanged);

    private void CaptureRawBytesOnFirstFailure(int attempt, ref byte[]? rawKey, ref byte[]? rawValue)
    {
        if (attempt == 1 &&
            _deadLetterPolicy is not null &&
            _consumer is IRawRecordAccessor accessor &&
            accessor.TryGetCurrentRawRecord(out ReadOnlyMemory<byte> rawKeyMemory, out ReadOnlyMemory<byte> rawValueMemory))
        {
            rawKey = rawKeyMemory.Equals(default(ReadOnlyMemory<byte>)) ? null : rawKeyMemory.ToArray();
            rawValue = rawValueMemory.Equals(default(ReadOnlyMemory<byte>)) ? null : rawValueMemory.ToArray();
        }
    }

    private async ValueTask<Exception?> RouteToDeadLetterAsync(
        ConsumeResult<TKey, TValue> result, ConsumeResult<TKey, TValue> routingResult,
        string sourceTopic, Exception exception,
        byte[]? rawKey, byte[]? rawValue, int failureCount,
        CancellationToken cancellationToken)
    {
        if (_dlqProducer is null || _deadLetterPolicy is null || _deadLetterOptions is null)
        {
            return new InvalidOperationException(
                "Dead letter routing is unavailable for the configured consumer.");
        }

        try
        {
            string dlqTopic = _deadLetterPolicy.GetDeadLetterTopic(sourceTopic);

            Serialization.Headers headers = DeadLetterHeaders.Build(
                routingResult, exception, failureCount,
                _deadLetterOptions.IncludeExceptionInHeaders);

            var message = new ProducerMessage<byte[]?, byte[]?>
            {
                Topic = dlqTopic,
                Key = rawKey,
                Value = rawValue,
                Headers = headers
            };

            await SendRoutedMessageAsync(message, cancellationToken).ConfigureAwait(false);

            LogMessageRoutedToDeadLetter(result.Topic, result.Partition, result.Offset, dlqTopic);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown (or drain timeout) cancelled the awaited DLQ write. Propagate so the
            // record stays in-doubt and is redelivered on restart instead of being committed
            // away without a durable dead-letter copy.
            throw;
        }
        catch (Exception dlqEx)
        {
            await OnDeadLetterRoutingFailedAsync(dlqEx, result, cancellationToken).ConfigureAwait(false);
            return dlqEx;
        }
    }

    private async ValueTask<RetryTopicRouteOutcome> TryRouteToRetryTopicAsync(
        ConsumeResult<TKey, TValue> result, ConsumeResult<TKey, TValue> routingResult, string sourceTopic,
        byte[]? rawKey, byte[]? rawValue, int failureCount,
        CancellationToken cancellationToken)
    {
        if (_dlqProducer is null ||
            _retryTopicOptions?.IsEnabled != true)
        {
            return new RetryTopicRouteOutcome(RetryTopicRouteResult.Disabled, null);
        }

        if (!_retryTopicOptions.TryGetRetryTopic(sourceTopic, failureCount, out string retryTopic, out TimeSpan delay))
        {
            return new RetryTopicRouteOutcome(RetryTopicRouteResult.Exhausted, null);
        }

        // The partition's next owner routes the record itself; a copy from here would be a duplicate.
        if (AbandonIfOwnershipChanged(result))
        {
            return new RetryTopicRouteOutcome(RetryTopicRouteResult.OwnershipEnded, null);
        }

        try
        {
            DateTimeOffset dueAt = DateTimeOffset.UtcNow + delay;
            Serialization.Headers headers = RetryTopicHeaders.Build(routingResult, failureCount, delay, dueAt);
            var message = new ProducerMessage<byte[]?, byte[]?>
            {
                Topic = retryTopic,
                Key = rawKey,
                Value = rawValue,
                Headers = headers
            };

            await SendRoutedMessageAsync(message, cancellationToken).ConfigureAwait(false);

            LogMessageRoutedToRetryTopic(result.Topic, result.Partition, result.Offset, retryTopic, delay, failureCount);
            return new RetryTopicRouteOutcome(RetryTopicRouteResult.Routed, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Same as the DLQ path: an awaited retry-topic write cancelled by shutdown must
            // propagate so the record is redelivered rather than committed away.
            throw;
        }
        catch (Exception retryEx)
        {
            await OnRetryTopicRoutingFailedAsync(retryEx, result, cancellationToken).ConfigureAwait(false);
            return new RetryTopicRouteOutcome(RetryTopicRouteResult.Failed, retryEx);
        }
    }

    private readonly record struct RetryTopicRouteOutcome(
        RetryTopicRouteResult Result,
        Exception? RoutingException);

    private enum RetryTopicRouteResult
    {
        Disabled,
        Routed,
        Exhausted,
        Failed,

        /// <summary>The record's partition was revoked, lost or reassigned; nothing was produced.</summary>
        OwnershipEnded
    }

    private IKafkaProducer<byte[]?, byte[]?> BuildDlqProducer()
    {
        if (_deadLetterOptions?.BootstrapServers is null && _deadLetterOptions?.ConfigureProducer is null)
        {
            throw new InvalidOperationException(
                "Dead letter or retry topic producer bootstrap servers must be configured. " +
                "Call WithBootstrapServers() on the dead letter queue builder, " +
                "or provide a ConfigureProducer action that sets bootstrap servers.");
        }

        ProducerBuilder<byte[]?, byte[]?> builder = Kafka.CreateProducer<byte[]?, byte[]?>()
            .WithClientId("dekaf-dlq-producer")
            .WithAcks(Acks.All);

        if (_deadLetterOptions?.BootstrapServers is not null)
        {
            builder.WithBootstrapServers(_deadLetterOptions.BootstrapServers);
        }

        _deadLetterOptions?.ConfigureProducer?.Invoke(builder);

        return builder.Build();
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Error, Message = "Error processing message from {Topic}")]
    private partial void LogProcessingError(Exception ex, string? topic);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dead letter routing is disabled: consumer {ConsumerType} does not support raw record tracking, so failed messages will not be routed despite DeadLetterOptions being configured")]
    private partial void LogDeadLetterRoutingUnavailable(string consumerType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message from {Topic}[{Partition}]@{Offset} failed processing {FailureCount} time(s) at {FailureStage} and was explicitly discarded")]
    private partial void LogMessageDiscarded(
        string topic,
        int partition,
        long offset,
        int failureCount,
        MessageFailureStage failureStage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Skipping shutdown drain: the consume loop stopped with an in-doubt failed record; draining would mark it processed and commit it away. It will be redelivered on restart.")]
    private partial void LogDrainSkippedForInDoubtRecord();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping the final explicit commit: it would vouch for the in-doubt failed record. The consumer's close commit covers proven offsets only; the record will be redelivered on restart.")]
    private partial void LogFinalCommitSkippedForInDoubtRecord();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stop wait ended while a record was still being processed. Skipping the shutdown drain and any final commit that would vouch for that record; it will be redelivered on restart.")]
    private partial void LogStopWaitExpiredWithActiveProcessing();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The consume loop did not end within {Timeout} after cancellation; disposing the consumer while a record is still being processed")]
    private partial void LogProcessingLoopStillActiveAtDisposal(TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Information, Message = "Started consuming from topics: {Topics}")]
    private partial void LogStartedConsuming(string topics);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer service stopping")]
    private partial void LogConsumerServiceStopping();

    [LoggerMessage(Level = LogLevel.Error, Message = "Consumer service failed")]
    private partial void LogConsumerServiceFailed(Exception ex);

    [LoggerMessage(Message = "Consumer initialization, subscription, or polling failed; restart attempt {RestartAttempt} in {Delay}. Further failures with the same cause are summarised every {SummaryInterval}")]
    private partial void LogConsumerServiceRestarting(Exception ex, LogLevel level, int restartAttempt, TimeSpan delay, TimeSpan summaryInterval);

    [LoggerMessage(Message = "Consumer service is still failing with {ExceptionType}: {ExceptionMessage} after {FailureCount} consecutive attempts over {Elapsed}; restart attempt {RestartAttempt} in {Delay}")]
    private partial void LogConsumerServiceStillFailing(
        LogLevel level, string exceptionType, string exceptionMessage, int failureCount, TimeSpan elapsed, int restartAttempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Consumer service failed again with {ExceptionType}: {ExceptionMessage} ({FailureCount} consecutive attempts); restart attempt {RestartAttempt} in {Delay}")]
    private partial void LogConsumerServiceRestartRepeated(
        string exceptionType, string exceptionMessage, int failureCount, int restartAttempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer service recovered after {FailureCount} failed attempts over {Elapsed}")]
    private partial void LogConsumerServiceRecovered(int failureCount, TimeSpan elapsed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopping consumer service")]
    private partial void LogStoppingConsumerService();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to commit offsets during shutdown")]
    private partial void LogCommitOffsetsFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Final offset commit succeeded during shutdown")]
    private partial void LogFinalOffsetCommitSucceeded();

    [LoggerMessage(Level = LogLevel.Information, Message = "Draining buffered messages before shutdown")]
    private partial void LogDrainingBufferedMessages();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Drain progress: {DrainedCount} message(s) processed so far")]
    private partial void LogDrainProgress(int drainedCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Drain completed, {DrainedCount} buffered message(s) processed")]
    private partial void LogDrainCompleted(int drainedCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Drain timed out after {Timeout}, {DrainedCount} message(s) were processed before timeout")]
    private partial void LogDrainTimedOut(TimeSpan timeout, int drainedCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error during drain of buffered messages")]
    private partial void LogDrainFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Drain of buffered messages stopped on the failure the consumer service already reported: {ExceptionType}: {ExceptionMessage}")]
    private partial void LogDrainStoppedByReportedFailure(string exceptionType, string exceptionMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Consumer disposal timed out after {Timeout}")]
    private partial void LogConsumerDisposalTimedOut(TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error during consumer disposal")]
    private partial void LogConsumerDisposalError(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Message from {Topic}[{Partition}]@{Offset} routed to dead letter topic {DlqTopic}")]
    private partial void LogMessageRoutedToDeadLetter(string topic, int partition, long offset, string dlqTopic);

    [LoggerMessage(Level = LogLevel.Information, Message = "Message from {Topic}[{Partition}]@{Offset} routed to retry topic {RetryTopic} for {Delay} after failure {FailureCount}")]
    private partial void LogMessageRoutedToRetryTopic(string topic, int partition, long offset, string retryTopic, TimeSpan delay, int failureCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Delaying retry topic message {Topic}[{Partition}]@{Offset} for {Delay}")]
    private partial void LogRetryTopicDelay(string topic, int partition, long offset, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Partition {Topic}[{Partition}] was revoked while message @{Offset} was processed; its next owner redelivers it, so it is not postponed here")]
    private partial void LogPostponementSkippedForRevokedPartition(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Information, Message = "Partition {Topic}[{Partition}] was revoked while message @{Offset} was processed; its next owner redelivers it, so it is not retried or routed here")]
    private partial void LogProcessingAbandonedForRevokedPartition(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Information, Message = "Partition {Topic}[{Partition}] was revoked while message @{Offset} was processed; its offset is not stored")]
    private partial void LogResolvedOffsetNotStoredForRevokedPartition(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Resumed partition {Topic}[{Partition}] after {Delay}")]
    private partial void LogPartitionResumed(string topic, int partition, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message from {Topic}[{Partition}]@{Offset} failed at {FailureStage}; redelivery {Attempt} in {Delay}")]
    private partial void LogMessageRedelivering(
        string topic,
        int partition,
        long offset,
        MessageFailureStage failureStage,
        int attempt,
        TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to resume partition {Topic}[{Partition}]")]
    private partial void LogPartitionResumeFailed(Exception ex, string topic, int partition);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to route message from {Topic}[{Partition}]@{Offset} to dead letter queue")]
    private partial void LogDeadLetterRoutingFailed(Exception ex, string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to route message from {Topic}[{Partition}]@{Offset} to retry topic")]
    private partial void LogRetryTopicRoutingFailed(Exception ex, string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to flush DLQ producer during shutdown")]
    private partial void LogDlqProducerFlushError(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error during DLQ producer disposal")]
    private partial void LogDlqProducerDisposalError(Exception ex);

    #endregion
}

/// <summary>
/// Extension methods for adding Kafka consumer hosted services.
/// </summary>
public static class HostingExtensions
{
    /// <summary>
    /// Adds a Kafka consumer hosted service.
    /// </summary>
    public static IHostBuilder UseKafkaConsumer<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService,
        TKey,
        TValue>(this IHostBuilder builder)
        where TService : KafkaConsumerService<TKey, TValue>
    {
        return builder.ConfigureServices((context, services) => services.AddHostedService<TService>());
    }
}
