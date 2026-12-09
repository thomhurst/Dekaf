using System.Buffers;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Serialization;
using Dekaf.Telemetry;

namespace Dekaf.Testing;

internal interface IInMemoryPreparedTransaction
{
    bool IsCompleted
    {
        get;
    }
    bool IsPrepared
    {
        get;
    }
    PreparedTransactionState PreparedState
    {
        get;
    }
    object TransactionalIdentity
    {
        get;
    }

    ValueTask CompletePreparedAsync(
        IInMemoryTransactionRecoveryContext recoveryContext,
        bool committed,
        CancellationToken cancellationToken);
}

internal interface IInMemoryTransactionRecoveryContext
{
    InMemoryProducerSession Session
    {
        get;
    }

    void ThrowIfFatalTransactionError();
    ValueTask ApplyFaultAsync(KafkaFaultScope scope, CancellationToken cancellationToken);
    FatalTransactionException CaptureFatalTransactionException(FatalTransactionException exception);
}

/// <summary>
/// In-memory <see cref="IKafkaProducer{TKey,TValue}"/> backed by an <see cref="InMemoryKafkaCluster"/>.
/// </summary>
public sealed class InMemoryProducer<TKey, TValue> :
    IKafkaProducer<TKey, TValue>,
    IProducerMetadata,
    IInMemoryTransactionRecoveryContext
{
    private static readonly IReadOnlyList<int> s_singleBrokerIds =
        new ReadOnlyCollection<int>([0]);

    internal Action? TransactionCompletionPublishedTestHook;

    private readonly InMemoryKafkaCluster _cluster;
    private readonly ISerializer<TKey> _keySerializer;
    private readonly ISerializer<TValue> _valueSerializer;
    // Non-null when the caller configured an IAsyncSerializer for that component. The matching
    // synchronous slot then holds a throwing placeholder, mirroring KafkaProducer: reaching it
    // means a produce path missed the asynchronous divert and must fail loudly.
    private readonly IAsyncSerializer<TKey>? _asyncKeySerializer;
    private readonly IAsyncSerializer<TValue>? _asyncValueSerializer;
    private readonly bool _requiresAsyncSerialization;
    private readonly bool _keyProducesRecordHeaders;
    private readonly bool _valueProducesRecordHeaders;
    private readonly object _transactionGate = new();
    private readonly string? _transactionalId;
    private readonly int _maxRequestSize;
    private readonly object _transactionalIdentity;
    // Both are set by the first InitTransactionsAsync that reaches the cluster.
    private InMemoryTransactionalId? _coordinatorState;
    private InMemoryProducerSession? _session;
    private InMemoryTransaction? _activeTransaction;
    private FatalTransactionException? _fatalTransactionException;
    private IInMemoryPreparedTransaction? _pendingPreparedTransaction;
    private bool _preparedRecoveryInProgress;
    private bool _transactionsInitialized;
    private TaskCompletionSource? _preparedRecoveryCompletion;
    private TaskCompletionSource? _disposeCompletion;
    private bool _disposeStarted;
    private bool _disposed;

    public InMemoryProducer(InMemoryKafkaCluster cluster)
        : this(cluster, options: null)
    {
    }

    public InMemoryProducer(
        InMemoryKafkaCluster cluster,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer)
        : this(cluster, keySerializer, valueSerializer, options: null)
    {
    }

    /// <summary>
    /// Creates a producer that awaits <see cref="IAsyncSerializer{T}"/> for both components.
    /// </summary>
    public InMemoryProducer(
        InMemoryKafkaCluster cluster,
        IAsyncSerializer<TKey> keySerializer,
        IAsyncSerializer<TValue> valueSerializer)
        : this(cluster, keySerializer, valueSerializer, options: null)
    {
    }

    /// <summary>
    /// Creates a producer with a synchronous key serializer and an asynchronous value serializer.
    /// </summary>
    public InMemoryProducer(
        InMemoryKafkaCluster cluster,
        ISerializer<TKey> keySerializer,
        IAsyncSerializer<TValue> valueSerializer)
        : this(cluster, keySerializer, valueSerializer, options: null)
    {
    }

    /// <summary>
    /// Creates a producer with an asynchronous key serializer and a synchronous value serializer.
    /// </summary>
    public InMemoryProducer(
        InMemoryKafkaCluster cluster,
        IAsyncSerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer)
        : this(cluster, keySerializer, valueSerializer, options: null)
    {
    }

    /// <summary>
    /// Creates a producer with options, such as an identity for prepared transaction recovery.
    /// </summary>
    public InMemoryProducer(InMemoryKafkaCluster cluster, InMemoryProducerOptions? options)
        : this(cluster, InMemorySerdeResolver.Serializer<TKey>(), InMemorySerdeResolver.Serializer<TValue>(), options)
    {
    }

    /// <summary>
    /// Creates a producer with custom serializers and options, such as an identity for prepared transaction recovery.
    /// </summary>
    public InMemoryProducer(
        InMemoryKafkaCluster cluster,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        InMemoryProducerOptions? options)
        : this(
            cluster,
            InMemorySerdeResolver.Required(keySerializer, nameof(keySerializer)),
            InMemorySerdeResolver.Required(valueSerializer, nameof(valueSerializer)),
            null,
            null,
            options)
    {
    }

    /// <summary>
    /// Creates a producer with custom serializers and options, such as an identity for prepared transaction recovery.
    /// </summary>
    public InMemoryProducer(
        InMemoryKafkaCluster cluster,
        IAsyncSerializer<TKey> keySerializer,
        IAsyncSerializer<TValue> valueSerializer,
        InMemoryProducerOptions? options)
        : this(
            cluster,
            null,
            null,
            InMemorySerdeResolver.Required(keySerializer, nameof(keySerializer)),
            InMemorySerdeResolver.Required(valueSerializer, nameof(valueSerializer)),
            options)
    {
    }

    /// <summary>
    /// Creates a producer with custom serializers and options, such as an identity for prepared transaction recovery.
    /// </summary>
    public InMemoryProducer(
        InMemoryKafkaCluster cluster,
        ISerializer<TKey> keySerializer,
        IAsyncSerializer<TValue> valueSerializer,
        InMemoryProducerOptions? options)
        : this(
            cluster,
            InMemorySerdeResolver.Required(keySerializer, nameof(keySerializer)),
            null,
            null,
            InMemorySerdeResolver.Required(valueSerializer, nameof(valueSerializer)),
            options)
    {
    }

    /// <summary>
    /// Creates a producer with custom serializers and options, such as an identity for prepared transaction recovery.
    /// </summary>
    public InMemoryProducer(
        InMemoryKafkaCluster cluster,
        IAsyncSerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        InMemoryProducerOptions? options)
        : this(
            cluster,
            null,
            InMemorySerdeResolver.Required(valueSerializer, nameof(valueSerializer)),
            InMemorySerdeResolver.Required(keySerializer, nameof(keySerializer)),
            null,
            options)
    {
    }

    private InMemoryProducer(
        InMemoryKafkaCluster cluster,
        ISerializer<TKey>? keySerializer,
        ISerializer<TValue>? valueSerializer,
        IAsyncSerializer<TKey>? asyncKeySerializer,
        IAsyncSerializer<TValue>? asyncValueSerializer,
        InMemoryProducerOptions? options = null)
    {
        _cluster = cluster ?? throw new ArgumentNullException(nameof(cluster));
        _transactionalId = options?.TransactionalId;
        _maxRequestSize = options?.MaxRequestSize ?? ProduceRequestSizeCalculator.DefaultMaxRequestSize;
        _transactionalIdentity = (object?)_transactionalId ?? new object();
        _asyncKeySerializer = asyncKeySerializer;
        _asyncValueSerializer = asyncValueSerializer;
        _keySerializer = asyncKeySerializer is null
            ? keySerializer!
            : AsyncOnlySerializerPlaceholder<TKey>.Instance;
        _valueSerializer = asyncValueSerializer is null
            ? valueSerializer!
            : AsyncOnlySerializerPlaceholder<TValue>.Instance;
        _requiresAsyncSerialization = asyncKeySerializer is not null || asyncValueSerializer is not null
            || keySerializer is IAsyncSerializerPreparer<TKey>
            || valueSerializer is IAsyncSerializerPreparer<TValue>;
        _keyProducesRecordHeaders = (asyncKeySerializer as IRecordHeaderSerializer
            ?? keySerializer as IRecordHeaderSerializer) is { ProducesRecordHeaders: true };
        _valueProducesRecordHeaders = (asyncValueSerializer as IRecordHeaderSerializer
            ?? valueSerializer as IRecordHeaderSerializer) is { ProducesRecordHeaders: true };
    }

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ProducerPartitionMetadata>> GetPartitionsForAsync(
        string topic,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (!_cluster.TryGetTopicPartitionCount(topic, out int partitionCount))
        {
            ErrorCode error = InMemoryKafkaCluster.GetMissingTopicError(topic);
            throw error == ErrorCode.UnknownTopicOrPartition
                ? CreateMissingTopicTimeoutException(topic)
                : KafkaException.FromErrorCode(error, $"Topic '{topic}' does not exist.");
        }

        var result = new ProducerPartitionMetadata[partitionCount];
        for (int i = 0; i < partitionCount; i++)
        {
            result[i] = new ProducerPartitionMetadata
            {
                TopicPartition = new TopicPartition(topic, i),
                LeaderId = 0,
                LeaderEpoch = 0,
                ReplicaIds = s_singleBrokerIds,
                InSyncReplicaIds = s_singleBrokerIds,
                OfflineReplicaIds = Array.Empty<int>()
            };
        }

        return new ValueTask<IReadOnlyList<ProducerPartitionMetadata>>(
            new ReadOnlyCollection<ProducerPartitionMetadata>(result));
    }

    public ValueTask<RecordMetadata> ProduceAsync(
        ProducerMessage<TKey, TValue> message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();

        return ProduceCoreAsync(
            message.Topic,
            message.Partition,
            message.Key,
            message.Value,
            message.Headers,
            message.Timestamp ?? DateTimeOffset.UtcNow,
            cancellationToken);
    }

    public ValueTask<RecordMetadata> ProduceAsync(
        string topic,
        TKey? key,
        TValue value,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return ProduceCoreAsync(topic, partition: null, key, value, headers: null, DateTimeOffset.UtcNow, cancellationToken);
    }

    public ValueTask FireAsync(ProducerMessage<TKey, TValue> message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();

        return FireAndForgetCoreAsync(
            message.Topic,
            message.Partition,
            message.Key,
            message.Value,
            message.Headers,
            message.Timestamp ?? DateTimeOffset.UtcNow);
    }

    public ValueTask FireAsync(string topic, TKey? key, TValue value)
    {
        ThrowIfDisposed();
        return FireAndForgetCoreAsync(topic, partition: null, key, value, headers: null, DateTimeOffset.UtcNow);
    }

    public async ValueTask FireAsync(
        ProducerMessage<TKey, TValue> message,
        Action<RecordMetadata, Exception?> deliveryHandler)
    {
        ArgumentNullException.ThrowIfNull(deliveryHandler);

        RecordMetadata metadata;
        try
        {
            ArgumentNullException.ThrowIfNull(message);
            ThrowIfDisposed();
            ThrowIfFatalTransactionError();
            ThrowIfProducerCannotProduce();
            ThrowIfTopicMissingForFire(message.Topic, message.Partition);
            metadata = await ProduceAsync(message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            InvokeDeliveryHandler(deliveryHandler, default, ex);
            return;
        }

        InvokeDeliveryHandler(deliveryHandler, metadata, null);
    }

    private static void InvokeDeliveryHandler(
        Action<RecordMetadata, Exception?> deliveryHandler,
        RecordMetadata metadata,
        Exception? deliveryError)
    {
        try
        {
            deliveryHandler(metadata, deliveryError);
        }
        catch
        {
            // Match the production producer: callback exceptions do not change delivery
            // outcomes or escape to the sender. Handlers own their exception handling.
        }
    }

    public async Task<RecordMetadata[]> ProduceAllAsync(
        IEnumerable<ProducerMessage<TKey, TValue>> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Like the real producer, read the whole input before the first send. The input can run any code, so the
        // transaction that loses the records is the one that was open before.
        InMemoryTransaction? transaction = Volatile.Read(ref _activeTransaction);
        ProducerMessage<TKey, TValue>[] batch;
        try
        {
            batch = messages.ToArray();
        }
        catch
        {
            // The records are lost, so the real producer does not treat an open transaction as empty.
            transaction?.MarkWorkAttempted();
            throw;
        }

        var results = new RecordMetadata[batch.Length];
        ExceptionDispatchInfo? failure = null;

        // One at a time, so records for one partition keep their order when a send is delayed or paused.
        for (int i = 0; i < batch.Length; i++)
        {
            ValueTask<RecordMetadata> pending;
            try
            {
                pending = ProduceAsync(batch[i], cancellationToken);
            }
            catch (Exception exception)
            {
                // The producer did not accept the message, for example because it is disposed or the
                // token is cancelled. The real producer does not send the remaining messages either.
                failure = SelectBatchFailure(failure, exception);
                break;
            }

            try
            {
                results[i] = await pending.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = SelectBatchFailure(failure, exception);
            }
        }

        failure?.Throw();
        return results;
    }

    public async Task<RecordMetadata[]> ProduceAllAsync(
        string topic,
        IEnumerable<(TKey? Key, TValue Value)> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(messages);

        return await ProduceAllAsync(
            messages.Select(message => new ProducerMessage<TKey, TValue>
            {
                Topic = topic,
                Key = message.Key,
                Value = message.Value
            }),
            cancellationToken).ConfigureAwait(false);
    }

    // Same choice as ProduceAllCompletion: the first failure in input order, but any other failure
    // replaces a cancellation.
    private static ExceptionDispatchInfo SelectBatchFailure(ExceptionDispatchInfo? current, Exception candidate)
    {
        return current is null ||
               (current.SourceException is OperationCanceledException && candidate is not OperationCanceledException)
            ? ExceptionDispatchInfo.Capture(candidate)
            : current;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return ValueTask.CompletedTask;
    }

    public ValueTask PurgeAsync(PurgeOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if ((options & PurgeOptions.All) == PurgeOptions.None)
        {
            return ValueTask.CompletedTask;
        }

        if (Volatile.Read(ref _activeTransaction) is { IsCompleted: false } ||
            Volatile.Read(ref _pendingPreparedTransaction) is { IsCompleted: false } ||
            Volatile.Read(ref _preparedRecoveryInProgress))
        {
            throw new InvalidOperationException(
                "PurgeAsync cannot be called while a transaction is active. Commit or abort the transaction before purging buffered records.");
        }

        return ValueTask.CompletedTask;
    }

    public void RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        ThrowIfDisposed();
    }

    public void UnregisterMetricFromSubscription(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ThrowIfDisposed();
    }

    public ITransaction<TKey, TValue> BeginTransaction()
    {
        ThrowIfFatalTransactionError();

        lock (_transactionGate)
        {
            ThrowIfDisposingOrDisposed();
            if (!Volatile.Read(ref _transactionsInitialized))
            {
                throw new InvalidOperationException(
                    "Transactions not initialized. Call InitTransactionsAsync() before BeginTransaction().");
            }

            if (_preparedRecoveryInProgress)
            {
                throw new InvalidOperationException("A prepared transaction recovery is already in progress.");
            }

            if (_pendingPreparedTransaction is { IsCompleted: false } ||
                _activeTransaction is { IsCompleted: false, IsPrepared: true })
            {
                throw new InvalidOperationException(
                    "A prepared transaction is waiting for completion. Complete, commit, or abort it before starting a new one.");
            }

            if (_activeTransaction is { IsCompleted: false })
            {
                throw new InvalidOperationException("A transaction is already active.");
            }

            var transaction = new InMemoryTransaction(
                this, new InMemoryTransactionMarker(_coordinatorState!, _session!));
            Volatile.Write(ref _activeTransaction, transaction);
            return transaction;
        }
    }

    public ValueTask InitTransactionsAsync(CancellationToken cancellationToken = default)
    {
        return InitTransactionsAsync(keepPreparedTransaction: false, cancellationToken);
    }

    public async ValueTask InitTransactionsAsync(bool keepPreparedTransaction, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfFatalTransactionError();
        TaskCompletionSource recoveryCompletion;
        lock (_transactionGate)
        {
            ThrowIfDisposingOrDisposed();
            if (_activeTransaction is { IsCompleted: false, IsPrepared: false })
            {
                throw new InvalidOperationException("A transaction is already active. Commit or abort it before initializing transactions.");
            }

            recoveryCompletion = StartPreparedRecovery();
        }

        try
        {
            await ApplyFaultAsync(
                new KafkaFaultScope(KafkaFaultOperation.InitializeTransactions),
                cancellationToken).ConfigureAwait(false);

            IInMemoryPreparedTransaction? transaction = StartInitialization();
            lock (_transactionGate)
            {
                Volatile.Write(ref _pendingPreparedTransaction, transaction);
            }

            if (transaction is not null && !keepPreparedTransaction)
            {
                await transaction.CompletePreparedAsync(this, committed: false, cancellationToken).ConfigureAwait(false);
            }

            _cluster.FinishProducerInitialization(_coordinatorState!, _session!);
            Volatile.Write(ref _transactionsInitialized, true);
        }
        finally
        {
            FinishPreparedRecovery(recoveryCompletion);
        }
    }

    // Runs inside the recovery that StartPreparedRecovery claimed, so no other initialization of this producer runs.
    private IInMemoryPreparedTransaction? StartInitialization()
    {
        _coordinatorState ??= _transactionalId is null
            ? _cluster.CreatePrivateTransactionalId()
            : _cluster.GetOrCreateTransactionalId(_transactionalId);
        try
        {
            // A producer that was never initialized has no epoch to fence, so its retry takes the ID over again.
            _session = _cluster.StartProducerInitialization(
                _coordinatorState,
                Volatile.Read(ref _transactionsInitialized) ? _session : null,
                _transactionalIdentity,
                out IInMemoryPreparedTransaction? preparedTransaction);
            return preparedTransaction;
        }
        catch (FatalTransactionException exception)
        {
            throw CaptureFatalTransactionException(exception);
        }
    }

    public async ValueTask CompletePreparedTransactionAsync(
        PreparedTransactionState preparedState,
        bool committed,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!preparedState.HasTransaction)
        {
            throw new ArgumentException("Prepared transaction state must identify a transaction.", nameof(preparedState));
        }

        ThrowIfDisposed();
        ThrowIfFatalTransactionError();

        IInMemoryPreparedTransaction? transaction;
        TaskCompletionSource recoveryCompletion;
        lock (_transactionGate)
        {
            ThrowIfDisposingOrDisposed();
            if (_preparedRecoveryInProgress)
            {
                throw new InvalidOperationException("A prepared transaction recovery is already in progress.");
            }

            if (_pendingPreparedTransaction is { IsCompleted: true })
            {
                Volatile.Write(ref _pendingPreparedTransaction, null);
            }

            transaction = _pendingPreparedTransaction ?? (IInMemoryPreparedTransaction?)_activeTransaction;
            if (!Volatile.Read(ref _transactionsInitialized) ||
                transaction is null || transaction.IsCompleted || !transaction.IsPrepared ||
                transaction.PreparedState != preparedState)
            {
                throw new TransactionException(ErrorCode.InvalidTxnState,
                    "Prepared transaction state does not match the pending prepared transaction.")
                {
                    TransactionalId = _transactionalId
                };
            }

            recoveryCompletion = StartPreparedRecovery();
        }

        try
        {
            await transaction.CompletePreparedAsync(this, committed, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            FinishPreparedRecovery(recoveryCompletion);
        }
    }

    // Called under _transactionGate. Disposal waits for both initialization and completion.
    private TaskCompletionSource StartPreparedRecovery()
    {
        if (_preparedRecoveryInProgress)
        {
            throw new InvalidOperationException("A prepared transaction recovery is already in progress.");
        }

        Volatile.Write(ref _preparedRecoveryInProgress, true);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _preparedRecoveryCompletion = completion;
        return completion;
    }

    private void FinishPreparedRecovery(TaskCompletionSource completion)
    {
        lock (_transactionGate)
        {
            if (_pendingPreparedTransaction is { IsCompleted: true })
            {
                Volatile.Write(ref _pendingPreparedTransaction, null);
            }

            Volatile.Write(ref _preparedRecoveryInProgress, false);
            completion.TrySetResult();
            _preparedRecoveryCompletion = null;
        }
    }

    public ITopicProducer<TKey, TValue> ForTopic(string topic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ThrowIfDisposed();
        return new InMemoryTopicProducer(this, topic);
    }

    public ValueTask DisposeAsync()
    {
        InMemoryTransaction? transaction;
        Task? preparedRecovery;
        TaskCompletionSource disposeCompletion;
        lock (_transactionGate)
        {
            if (_disposeCompletion is not null)
            {
                return new ValueTask(_disposeCompletion.Task);
            }

            Volatile.Write(ref _disposeStarted, true);
            disposeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeCompletion = disposeCompletion;
            transaction = _activeTransaction;
            preparedRecovery = _preparedRecoveryCompletion?.Task;
        }

        _ = DisposeCoreAsync(transaction, preparedRecovery, disposeCompletion);
        return new ValueTask(disposeCompletion.Task);
    }

    private async Task DisposeCoreAsync(
        InMemoryTransaction? transaction,
        Task? preparedRecovery,
        TaskCompletionSource disposeCompletion)
    {
        try
        {
            if (preparedRecovery is not null)
            {
                await preparedRecovery.ConfigureAwait(false);
            }

            if (transaction is { IsCompleted: false, IsPrepared: false })
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }

            Volatile.Write(ref _disposed, true);
            disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            disposeCompletion.TrySetException(exception);
        }
    }

    private ValueTask<RecordMetadata> ProduceCoreAsync(
        string topic,
        int? partition,
        TKey? key,
        TValue value,
        Headers? headers,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        return ProduceCoreAsync(
            topic,
            partition,
            key,
            value,
            headers,
            timestamp,
            KafkaFaultOperation.Produce,
            transactionMarker: null,
            cancellationToken);
    }

    private ValueTask<RecordMetadata> ProduceCoreAsync(
        string topic,
        int? partition,
        TKey? key,
        TValue value,
        Headers? headers,
        DateTimeOffset timestamp,
        KafkaFaultOperation faultOperation,
        InMemoryTransactionMarker? transactionMarker,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ThrowIfFatalTransactionError();
        if (transactionMarker is null)
        {
            ThrowIfProducerCannotProduce();
        }

        if (partition is < 0)
        {
            // Like the real producer, reject the record before the topic lookup and serialization.
            return ValueTask.FromException<RecordMetadata>(new ArgumentOutOfRangeException(
                nameof(partition), partition, "The partition must not be negative. Leave it unset to use the partitioner."));
        }

        if (key is not null && _keyProducesRecordHeaders
            || value is not null && _valueProducesRecordHeaders)
        {
            headers = headers is null ? new Headers() : new Headers(headers);
        }

        if (_requiresAsyncSerialization)
        {
            return ProduceWithPreparationAsync(
                topic,
                partition,
                key,
                value,
                headers,
                timestamp,
                faultOperation,
                transactionMarker,
                cancellationToken);
        }

        try
        {
            byte[] keyBytes = Serialize(_keySerializer, key, topic, SerializationComponent.Key, headers, out bool isKeyNull);
            byte[] valueBytes = Serialize(_valueSerializer, value, topic, SerializationComponent.Value, headers, out bool isValueNull);

            return ObserveFatalAsync(_cluster.AppendAsync(
                topic,
                partition,
                keyBytes,
                isKeyNull,
                valueBytes,
                isValueNull,
                headers?.ToArray(),
                timestamp,
                _transactionalId,
                _maxRequestSize,
                cancellationToken,
                faultOperation,
                transactionMarker));
        }
        catch (Exception exception)
        {
            // The real producer also reports a serializer or partition failure through the returned
            // task. ProduceAllAsync depends on this to send the remaining messages.
            return ValueTask.FromException<RecordMetadata>(exception);
        }
    }

    private async ValueTask FireAndForgetCoreAsync(
        string topic,
        int? partition,
        TKey? key,
        TValue value,
        Headers? headers,
        DateTimeOffset timestamp)
    {
        ThrowIfFatalTransactionError();
        ThrowIfProducerCannotProduce();
        ThrowIfTopicMissingForFire(topic, partition);
        try
        {
            await ProduceCoreAsync(topic, partition, key, value, headers, timestamp, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // Matches IKafkaProducer fire-and-forget delivery semantics: failures are not surfaced.
        }
    }

    // The real producer looks up the topic before it queues a fire-and-forget record, and reports a
    // missing topic as a metadata timeout. Failures after the lookup are delivery failures. It rejects
    // a negative partition before the lookup, which ProduceCoreAsync reports.
    private void ThrowIfTopicMissingForFire(string topic, int? partition)
    {
        if (partition is not < 0 && _cluster.IsTopicMissingForFire(topic))
        {
            throw CreateMissingTopicTimeoutException(topic);
        }
    }

    // Same type, error code and retriability as the real producer, but without the wait.
    private static KafkaTimeoutException CreateMissingTopicTimeoutException(string topic)
    {
        return new KafkaTimeoutException(
            TimeoutKind.Metadata,
            elapsed: TimeSpan.Zero,
            configured: TimeSpan.Zero,
            ErrorCode.UnknownTopicOrPartition,
            $"Topic '{topic}' does not exist.",
            isRetriable: false);
    }

    /// <summary>
    /// Produce path for asynchronous serializers and synchronous serializers with asynchronous
    /// preparation. Each non-null component uses its own serialization contract.
    /// </summary>
    private async ValueTask<RecordMetadata> ProduceWithPreparationAsync(
        string topic,
        int? partition,
        TKey? key,
        TValue value,
        Headers? headers,
        DateTimeOffset timestamp,
        KafkaFaultOperation faultOperation,
        InMemoryTransactionMarker? transactionMarker,
        CancellationToken cancellationToken)
    {
        // Null components skip their serializer entirely, matching the synchronous path.
        bool isKeyNull = key is null;
        byte[] keyBytes = isKeyNull
            ? []
            : await SerializeAsync(
                _asyncKeySerializer,
                _keySerializer,
                key!,
                topic,
                SerializationComponent.Key,
                headers,
                cancellationToken).ConfigureAwait(false);

        bool isValueNull = value is null;
        byte[] valueBytes = isValueNull
            ? []
            : await SerializeAsync(
                _asyncValueSerializer,
                _valueSerializer,
                value,
                topic,
                SerializationComponent.Value,
                headers,
                cancellationToken).ConfigureAwait(false);

        return await ObserveFatalAsync(_cluster.AppendAsync(
            topic,
            partition,
            keyBytes,
            isKeyNull,
            valueBytes,
            isValueNull,
            headers?.ToArray(),
            timestamp,
            _transactionalId,
            _maxRequestSize,
            cancellationToken,
            faultOperation,
            transactionMarker)).ConfigureAwait(false);
    }

    private ValueTask<RecordMetadata> ProduceTransactionAsync(
        InMemoryTransaction transaction,
        ProducerMessage<TKey, TValue> message,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ProduceCoreAsync(
            message.Topic,
            message.Partition,
            message.Key,
            message.Value,
            message.Headers,
            message.Timestamp ?? DateTimeOffset.UtcNow,
            KafkaFaultOperation.TransactionProduce,
            transaction.TransactionMarker,
            cancellationToken);
    }

    private ValueTask<RecordMetadata> ProduceTransactionAsync(
        InMemoryTransaction transaction,
        string topic,
        TKey? key,
        TValue value,
        CancellationToken cancellationToken)
    {
        return ProduceCoreAsync(
            topic,
            partition: null,
            key,
            value,
            headers: null,
            DateTimeOffset.UtcNow,
            KafkaFaultOperation.TransactionProduce,
            transaction.TransactionMarker,
            cancellationToken);
    }

    private async ValueTask ApplyFaultAsync(KafkaFaultScope scope, CancellationToken cancellationToken)
    {
        try
        {
            await _cluster.FaultPlan.ApplyAsync(scope, cancellationToken).ConfigureAwait(false);
        }
        catch (FatalTransactionException exception)
        {
            throw CaptureFatalTransactionException(exception);
        }
    }

    private ValueTask<T> ObserveFatalAsync<T>(ValueTask<T> operation)
    {
        return operation.IsCompletedSuccessfully
            ? operation
            : ObserveFatalSlowAsync(operation);
    }

    private async ValueTask<T> ObserveFatalSlowAsync<T>(ValueTask<T> operation)
    {
        try
        {
            return await operation.ConfigureAwait(false);
        }
        catch (FatalTransactionException exception)
        {
            throw CaptureFatalTransactionException(exception);
        }
    }

    private FatalTransactionException CaptureFatalTransactionException(FatalTransactionException exception)
    {
        return Interlocked.CompareExchange(ref _fatalTransactionException, exception, null) ?? exception;
    }

    InMemoryProducerSession IInMemoryTransactionRecoveryContext.Session => _session!;

    void IInMemoryTransactionRecoveryContext.ThrowIfFatalTransactionError()
    {
        ThrowIfFatalTransactionError();
    }

    ValueTask IInMemoryTransactionRecoveryContext.ApplyFaultAsync(
        KafkaFaultScope scope,
        CancellationToken cancellationToken)
    {
        return ApplyFaultAsync(scope, cancellationToken);
    }

    FatalTransactionException IInMemoryTransactionRecoveryContext.CaptureFatalTransactionException(
        FatalTransactionException exception)
    {
        return CaptureFatalTransactionException(exception);
    }

    private void ThrowIfFatalTransactionError()
    {
        if (Volatile.Read(ref _fatalTransactionException) is { } exception)
        {
            throw exception;
        }
    }

    private void CompleteTransaction(InMemoryTransaction transaction)
    {
        lock (_transactionGate)
        {
            transaction.PublishCompleted();
            Volatile.Read(ref TransactionCompletionPublishedTestHook)?.Invoke();
            if (ReferenceEquals(_activeTransaction, transaction))
            {
                Volatile.Write(ref _activeTransaction, null);
            }
        }
    }

    /// <summary>
    /// Encodes one non-null component, awaiting <paramref name="asyncSerializer"/> when the caller
    /// configured one and falling back to the synchronous serializer otherwise, so mixed
    /// configurations encode each component with its own serializer.
    /// </summary>
    private static async ValueTask<byte[]> SerializeAsync<T>(
        IAsyncSerializer<T>? asyncSerializer,
        ISerializer<T> serializer,
        T value,
        string topic,
        SerializationComponent component,
        Headers? headers,
        CancellationToken cancellationToken)
    {
        var writer = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = topic,
            Component = component,
            Headers = headers,
            IsNull = false
        };

        cancellationToken.ThrowIfCancellationRequested();
        if (asyncSerializer is not null)
        {
            await asyncSerializer.SerializeAsync(value, writer, context, cancellationToken).ConfigureAwait(false);
        }
        else if (serializer is IAsyncSerializerPreparationAdmission<T> admissionSerializer)
        {
            SerializerPreparationAdmission admission = await admissionSerializer.PrepareForSerializationAsync(value, context, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (admission.IsPrepared)
            {
                admissionSerializer.SerializePrepared(value, ref writer, context, in admission);
            }
            else
            {
                serializer.Serialize(value, ref writer, context);
            }
        }
        else
        {
            if (serializer is IAsyncSerializerPreparer<T> preparer)
            {
                await preparer.PrepareAsync(value, context, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            serializer.Serialize(value, ref writer, context);
        }

        return writer.WrittenSpan.ToArray();
    }

    private static byte[] Serialize<T>(
        ISerializer<T> serializer,
        T? value,
        string topic,
        SerializationComponent component,
        Headers? headers,
        out bool isNull)
    {
        if (value is null)
        {
            isNull = true;
            return [];
        }

        var writer = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = topic,
            Component = component,
            Headers = headers,
            IsNull = false
        };

        serializer.Serialize(value, ref writer, context);
        isNull = false;
        return writer.WrittenSpan.ToArray();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
    }

    private void ThrowIfDisposingOrDisposed()
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposeStarted) || Volatile.Read(ref _disposed),
            this);
    }

    private void ThrowIfProducerCannotProduce()
    {
        ThrowIfDisposingOrDisposed();
        bool transactionsInitialized = Volatile.Read(ref _transactionsInitialized);
        if (_transactionalId is not null || transactionsInitialized)
        {
            throw new TransactionException(ErrorCode.InvalidTxnState,
                transactionsInitialized
                    ? "Cannot produce outside a transaction handle. Call BeginTransaction() and use the transaction handle."
                    : "Cannot produce: transactions are not initialized. Call InitTransactionsAsync(), then BeginTransaction(), before producing.")
            {
                TransactionalId = _transactionalId
            };
        }

        if (Volatile.Read(ref _activeTransaction) is { IsCompleted: false } ||
            Volatile.Read(ref _pendingPreparedTransaction) is { IsCompleted: false } ||
            Volatile.Read(ref _preparedRecoveryInProgress))
        {
            throw new InvalidOperationException(
                "Cannot produce outside the active transaction; use the transaction handle.");
        }
    }

    private sealed class InMemoryTransaction :
        ITransaction<TKey, TValue>,
        IInMemoryPreparedTransaction
    {
        private const long MutationCountMask = uint.MaxValue;
        private readonly InMemoryProducer<TKey, TValue> _producer;
        private readonly object _completionGate = new();
        private readonly object _pendingOffsetsGate = new();
        private readonly Dictionary<string, InMemoryPendingGroupOffsets> _pendingOffsets = new(StringComparer.Ordinal);
        private TaskCompletionSource? _completionAttempt;
        private TaskCompletionSource? _mutationCompletion;
        private long _lifecycle;
        private AbortableTransactionException? _abortableException;
        private PreparedTransactionState _preparedState;
        private bool _prepared;
        private bool _workAttempted;

        public InMemoryTransaction(InMemoryProducer<TKey, TValue> producer, InMemoryTransactionMarker transactionMarker)
        {
            _producer = producer;
            TransactionMarker = transactionMarker;
        }

        public InMemoryTransactionMarker TransactionMarker
        {
            get;
        }

        public object TransactionalIdentity => _producer._transactionalIdentity;

        public bool IsCompleted => GetState(Volatile.Read(ref _lifecycle)) == TransactionLifecycleState.Completed;

        public bool IsPrepared => Volatile.Read(ref _prepared) ||
            GetState(Volatile.Read(ref _lifecycle)) == TransactionLifecycleState.Preparing;

        public PreparedTransactionState PreparedState => Volatile.Read(ref _prepared)
            ? _preparedState
            : PreparedTransactionState.Empty;

        public ValueTask<RecordMetadata> ProduceAsync(
            ProducerMessage<TKey, TValue> message,
            CancellationToken cancellationToken = default)
        {
            if (!TryEnterMutation("Cannot produce", out Exception admissionException))
            {
                return ValueTask.FromException<RecordMetadata>(admissionException);
            }

            MarkWorkAttempted();
            try
            {
                ValueTask<RecordMetadata> operation = _producer.ProduceTransactionAsync(this, message, cancellationToken);
                if (!operation.IsCompletedSuccessfully)
                {
                    return CompleteProduceAsync(operation);
                }

                ExitMutation();
                return operation;
            }
            catch (OperationCanceledException exception)
            {
                ExitMutation();
                return CanceledProduce(exception, cancellationToken);
            }
            catch (Exception exception)
            {
                OnProduceFailed(exception);
                ExitMutation();
                return FaultedProduce(exception);
            }
        }

        public ValueTask<RecordMetadata> ProduceAsync(
            string topic,
            TKey? key,
            TValue value,
            CancellationToken cancellationToken = default)
        {
            if (!TryEnterMutation("Cannot produce", out Exception admissionException))
            {
                return ValueTask.FromException<RecordMetadata>(admissionException);
            }

            MarkWorkAttempted();
            try
            {
                ValueTask<RecordMetadata> operation = _producer.ProduceTransactionAsync(this, topic, key, value, cancellationToken);
                if (!operation.IsCompletedSuccessfully)
                {
                    return CompleteProduceAsync(operation);
                }

                ExitMutation();
                return operation;
            }
            catch (OperationCanceledException exception)
            {
                ExitMutation();
                return CanceledProduce(exception, cancellationToken);
            }
            catch (Exception exception)
            {
                OnProduceFailed(exception);
                ExitMutation();
                return FaultedProduce(exception);
            }
        }

        private static ValueTask<RecordMetadata> CanceledProduce(
            OperationCanceledException exception,
            CancellationToken cancellationToken)
        {
            CancellationToken canceledToken = exception.CancellationToken.IsCancellationRequested
                ? exception.CancellationToken
                : cancellationToken.IsCancellationRequested
                    ? cancellationToken
                    : new CancellationToken(canceled: true);
            return new ValueTask<RecordMetadata>(Task.FromCanceled<RecordMetadata>(canceledToken));
        }

        private static ValueTask<RecordMetadata> FaultedProduce(Exception exception)
        {
            return new(Task.FromException<RecordMetadata>(exception));
        }

        private async ValueTask<RecordMetadata> CompleteProduceAsync(
            ValueTask<RecordMetadata> operation)
        {
            try
            {
                return await operation.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                OnProduceFailed(exception);
                throw;
            }
            finally
            {
                ExitMutation();
            }
        }

        public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            TransactionLifecycleState previousState = EnterCompletion("Cannot commit transaction", allowAbortable: false);
            try
            {
                ThrowIfAllWorkFailed("Cannot commit transaction", previousState);
                await _producer.ApplyFaultAsync(
                    new KafkaFaultScope(KafkaFaultOperation.CommitTransaction),
                    cancellationToken).ConfigureAwait(false);

                Complete(committed: true);
            }
            catch (FatalTransactionException exception)
            {
                RestoreAfterFailedCompletion(previousState);
                throw _producer.CaptureFatalTransactionException(exception);
            }
            catch (AbortableTransactionException exception)
            {
                _abortableException ??= exception;
                RestoreAfterFailedCompletion(TransactionLifecycleState.Abortable);
                throw;
            }
            catch
            {
                RestoreAfterFailedCompletion(previousState);
                throw;
            }
        }

        public ValueTask<PreparedTransactionState> PrepareAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TransitionToPrepared();
            try
            {
                ThrowIfAllWorkFailed("Cannot prepare transaction", TransactionLifecycleState.Active);
                _preparedState = new PreparedTransactionState(
                    TransactionMarker.Session.ProducerId, TransactionMarker.Session.ProducerEpoch);
                Volatile.Write(ref _prepared, true);
                _producer._cluster.RegisterPreparedTransaction(this, TransactionMarker);
                Volatile.Write(ref _lifecycle, Pack(TransactionLifecycleState.Prepared));
                return ValueTask.FromResult(PreparedState);
            }
            catch (AbortableTransactionException exception)
            {
                Volatile.Write(ref _lifecycle, Pack(TransactionLifecycleState.Active));
                MarkAbortable(exception);
                throw;
            }
            catch
            {
                Volatile.Write(ref _prepared, false);
                Volatile.Write(ref _lifecycle, Pack(TransactionLifecycleState.Active));
                throw;
            }
        }

        public async ValueTask AbortAsync(CancellationToken cancellationToken = default)
        {
            TransactionLifecycleState previousState = EnterCompletion("Cannot abort transaction", allowAbortable: true);
            try
            {
                await _producer.ApplyFaultAsync(
                    new KafkaFaultScope(KafkaFaultOperation.AbortTransaction),
                    cancellationToken).ConfigureAwait(false);

                Complete(committed: false);
            }
            catch (FatalTransactionException exception)
            {
                RestoreAfterFailedCompletion(previousState);
                throw _producer.CaptureFatalTransactionException(exception);
            }
            catch (AbortableTransactionException exception)
            {
                _abortableException ??= exception;
                RestoreAfterFailedCompletion(TransactionLifecycleState.Abortable);
                throw;
            }
            catch
            {
                RestoreAfterFailedCompletion(previousState);
                throw;
            }
        }

        public async ValueTask SendOffsetsToTransactionAsync(
            IEnumerable<TopicPartitionOffset> offsets,
            string consumerGroupId,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(offsets);
            ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroupId);
            EnterMutation("Cannot send offsets to transaction");
            try
            {
                TopicPartitionOffset[] snapshot = MaterializeOffsets(offsets);
                await _producer.ApplyFaultAsync(
                    new KafkaFaultScope(
                        KafkaFaultOperation.SendOffsetsToTransaction,
                        groupId: consumerGroupId),
                    cancellationToken).ConfigureAwait(false);

                StageOffsets(consumerGroupId, snapshot, metadata: null);
            }
            catch (FatalTransactionException exception)
            {
                throw _producer.CaptureFatalTransactionException(exception);
            }
            catch (AbortableTransactionException exception)
            {
                MarkAbortable(exception);
                throw;
            }
            finally
            {
                ExitMutation();
            }
        }

        public async ValueTask SendOffsetsToTransactionAsync(
            IEnumerable<TopicPartitionOffset> offsets,
            ConsumerGroupMetadata consumerGroupMetadata,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(offsets);
            ArgumentNullException.ThrowIfNull(consumerGroupMetadata);
            ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroupMetadata.GroupId);
            EnterMutation("Cannot send offsets to transaction");
            try
            {
                TopicPartitionOffset[] snapshot = MaterializeOffsets(offsets);
                await _producer.ApplyFaultAsync(
                    new KafkaFaultScope(
                        KafkaFaultOperation.SendOffsetsToTransaction,
                        groupId: consumerGroupMetadata.GroupId),
                    cancellationToken).ConfigureAwait(false);

                StageOffsets(consumerGroupMetadata.GroupId, snapshot, consumerGroupMetadata);
            }
            catch (FatalTransactionException exception)
            {
                throw _producer.CaptureFatalTransactionException(exception);
            }
            catch (AbortableTransactionException exception)
            {
                MarkAbortable(exception);
                throw;
            }
            finally
            {
                ExitMutation();
            }
        }

        public async ValueTask DisposeAsync()
        {
            while (!IsCompleted && !IsPrepared && !Volatile.Read(ref _producer._disposed))
            {
                // Fault plans accept arbitrary exceptions. Disposal is best-effort and must release the
                // producer slot after any injected abort failure without a generic catch clause.
                await AbortAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (TryEnterDisposalCompletion(out Task? ownedCompletion, out Task? mutationCompletion))
                {
                    if (mutationCompletion is not null)
                    {
                        await mutationCompletion.ConfigureAwait(false);
                    }

                    CompleteForDisposal();
                    return;
                }

                if (ownedCompletion is null)
                {
                    return;
                }

                await ownedCompletion.ConfigureAwait(false);
            }
        }

        public async ValueTask CompletePreparedAsync(
            IInMemoryTransactionRecoveryContext recoveryContext,
            bool committed,
            CancellationToken cancellationToken)
        {
            recoveryContext.ThrowIfFatalTransactionError();
            TransactionLifecycleState previousState = EnterCompletion(
                "Cannot complete prepared transaction",
                allowAbortable: !committed,
                recoveryContext);
            if (previousState != TransactionLifecycleState.Prepared &&
                previousState != TransactionLifecycleState.Abortable)
            {
                RestoreAfterFailedCompletion(previousState);
                throw new InvalidOperationException("Transaction is not prepared.");
            }

            try
            {
                await recoveryContext.ApplyFaultAsync(
                    new KafkaFaultScope(
                        committed
                            ? KafkaFaultOperation.CommitTransaction
                            : KafkaFaultOperation.AbortTransaction),
                    cancellationToken).ConfigureAwait(false);

                Complete(committed, recoveryContext);
            }
            catch (FatalTransactionException exception)
            {
                RestoreAfterFailedCompletion(previousState);
                throw recoveryContext.CaptureFatalTransactionException(exception);
            }
            catch (AbortableTransactionException exception)
            {
                _abortableException ??= exception;
                RestoreAfterFailedCompletion(TransactionLifecycleState.Abortable);
                throw;
            }
            catch
            {
                RestoreAfterFailedCompletion(previousState);
                throw;
            }
        }

        private void StageOffsets(
            string groupId,
            TopicPartitionOffset[] offsets,
            ConsumerGroupMetadata? metadata)
        {
            TopicPartitionOffset? missing;
            lock (_pendingOffsetsGate)
            {
                EnsureMutationActive("Cannot send offsets to transaction");
                missing = _producer._cluster.StageConsumerGroupOffsets(
                    TransactionMarker, _pendingOffsets, groupId, offsets, metadata);
            }

            if (missing is { } offset)
            {
                // The real producer retries a missing partition until max.block.ms. The transaction stays usable.
                throw new KafkaTimeoutException(
                    TimeoutKind.Transaction,
                    elapsed: TimeSpan.Zero,
                    configured: TimeSpan.Zero,
                    $"SendOffsetsToTransaction failed: partition {offset.Topic}-{offset.Partition} does not exist.");
            }
        }

        private void Complete(bool committed, IInMemoryTransactionRecoveryContext? recoveryContext = null)
        {
            FatalTransactionException? failure;
            lock (_pendingOffsetsGate)
            {
                failure = _producer._cluster.CompleteTransaction(
                    TransactionMarker,
                    (recoveryContext ?? _producer).Session,
                    committed,
                    _pendingOffsets,
                    this);
                _pendingOffsets.Clear();
            }

            if (failure is not null)
            {
                failure = (recoveryContext ?? _producer).CaptureFatalTransactionException(failure);
            }

            _producer.CompleteTransaction(this);
            if (failure is not null)
            {
                throw failure;
            }
        }

        private void CompleteForDisposal()
        {
            try
            {
                Complete(committed: false);
            }
            catch (FatalTransactionException exception)
            {
                // The producer is fenced, so the cluster already aborted the transaction.
                _producer.CaptureFatalTransactionException(exception);
                _producer.CompleteTransaction(this);
            }
        }

        // The same materialization as the real producer: an enumerable that fails or has an invalid offset loses
        // offsets, an empty one does not.
        private TopicPartitionOffset[] MaterializeOffsets(IEnumerable<TopicPartitionOffset> offsets)
        {
            try
            {
                TopicPartitionOffset[] snapshot = offsets.ToArray();
                TopicPartitionOffsetValidator.Validate(snapshot, nameof(offsets));
                if (snapshot.Length != 0)
                {
                    MarkWorkAttempted();
                }

                return snapshot;
            }
            catch
            {
                MarkWorkAttempted();
                throw;
            }
        }

        internal void MarkWorkAttempted()
        {
            Volatile.Write(ref _workAttempted, true);
        }

        /// <summary>
        /// Refuses to complete a transaction in which something was sent but nothing reached the cluster, as
        /// <see cref="KafkaProducer{TKey, TValue}"/> does: it is not empty, and completing it would hide the loss.
        /// </summary>
        private void ThrowIfAllWorkFailed(string operation, TransactionLifecycleState state)
        {
            if (state == TransactionLifecycleState.Prepared ||
                !Volatile.Read(ref _workAttempted) ||
                _producer._cluster.HasReachedCluster(TransactionMarker))
            {
                return;
            }

            throw new AbortableTransactionException(
                ErrorCode.InvalidTxnState,
                $"{operation}: every record and offset of the transaction failed before it was sent, so the " +
                "transaction must be aborted.")
            {
                TransactionalId = _producer._transactionalId
            };
        }

        private void EnterMutation(string operation)
        {
            if (!TryEnterMutation(operation, out Exception exception))
            {
                throw exception;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryEnterMutation(string operation, out Exception exception)
        {
            if (Volatile.Read(ref _producer._disposeStarted) || Volatile.Read(ref _producer._disposed))
            {
                exception = new ObjectDisposedException(_producer.GetType().FullName);
                return false;
            }

            if (Volatile.Read(ref _producer._fatalTransactionException) is { } fatalException)
            {
                exception = fatalException;
                return false;
            }

            while (true)
            {
                long lifecycle = Volatile.Read(ref _lifecycle);
                TransactionLifecycleState state = GetState(lifecycle);
                if (state != TransactionLifecycleState.Active)
                {
                    exception = ExceptionForState(operation, state);
                    return false;
                }

                if ((uint)lifecycle == uint.MaxValue)
                {
                    exception = new InvalidOperationException(
                        $"{operation}: too many concurrent transaction operations.");
                    return false;
                }

                if (Interlocked.CompareExchange(ref _lifecycle, lifecycle + 1, lifecycle) == lifecycle)
                {
                    exception = null!;
                    return true;
                }
            }
        }

        private void ExitMutation()
        {
            long lifecycle = Interlocked.Decrement(ref _lifecycle);
            if (GetState(lifecycle) == TransactionLifecycleState.Completing &&
                (lifecycle & MutationCountMask) == 0)
            {
                Volatile.Read(ref _mutationCompletion)?.TrySetResult();
            }
        }

        private void TransitionToPrepared()
        {
            _producer.ThrowIfDisposingOrDisposed();
            _producer.ThrowIfFatalTransactionError();

            while (true)
            {
                long lifecycle = Volatile.Read(ref _lifecycle);
                TransactionLifecycleState state = GetState(lifecycle);
                if (state != TransactionLifecycleState.Active)
                {
                    ThrowForState("Cannot prepare transaction", state);
                }

                if ((lifecycle & MutationCountMask) != 0)
                {
                    throw new InvalidOperationException(
                        "Cannot prepare transaction while transaction operations are in progress.");
                }

                if (Interlocked.CompareExchange(
                        ref _lifecycle,
                        Pack(TransactionLifecycleState.Preparing),
                        lifecycle) == lifecycle)
                {
                    return;
                }
            }
        }

        private void EnsureMutationActive(string operation)
        {
            long lifecycle = Volatile.Read(ref _lifecycle);
            TransactionLifecycleState state = GetState(lifecycle);
            if (state == TransactionLifecycleState.Active ||
                (state == TransactionLifecycleState.Completing &&
                 (lifecycle & MutationCountMask) != 0))
            {
                return;
            }

            ThrowForState(operation, state);
        }

        private TransactionLifecycleState EnterCompletion(
            string operation,
            bool allowAbortable,
            IInMemoryTransactionRecoveryContext? recoveryContext = null)
        {
            if (recoveryContext is null)
            {
                _producer.ThrowIfDisposed();
                _producer.ThrowIfFatalTransactionError();
            }
            else
            {
                recoveryContext.ThrowIfFatalTransactionError();
            }

            lock (_completionGate)
            {
                while (true)
                {
                    long lifecycle = Volatile.Read(ref _lifecycle);
                    TransactionLifecycleState state = GetState(lifecycle);
                    if (state is not (TransactionLifecycleState.Active or TransactionLifecycleState.Prepared) &&
                        !(allowAbortable && state == TransactionLifecycleState.Abortable))
                    {
                        ThrowForState(operation, state);
                    }

                    if ((lifecycle & MutationCountMask) != 0)
                    {
                        throw new InvalidOperationException(
                            $"{operation} while transaction operations are in progress.");
                    }

                    if (Interlocked.CompareExchange(
                            ref _lifecycle,
                            Pack(TransactionLifecycleState.Completing),
                            lifecycle) == lifecycle)
                    {
                        _completionAttempt = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        return state;
                    }
                }
            }
        }

        private void RestoreAfterFailedCompletion(TransactionLifecycleState state)
        {
            TaskCompletionSource? completion;
            lock (_completionGate)
            {
                // Local metadata rejection already aborted and published completion.
                if (GetState(Volatile.Read(ref _lifecycle)) == TransactionLifecycleState.Completed)
                {
                    return;
                }

                Volatile.Write(ref _lifecycle, Pack(state));
                completion = _completionAttempt;
                _completionAttempt = null;
            }

            completion?.TrySetResult();
        }

        private bool TryEnterDisposalCompletion(
            out Task? ownedCompletion,
            out Task? mutationCompletion)
        {
            lock (_completionGate)
            {
                while (true)
                {
                    long lifecycle = Volatile.Read(ref _lifecycle);
                    TransactionLifecycleState state = GetState(lifecycle);
                    if (state == TransactionLifecycleState.Completing)
                    {
                        ownedCompletion = _completionAttempt!.Task;
                        mutationCompletion = null;
                        return false;
                    }

                    if (state is not (TransactionLifecycleState.Active or TransactionLifecycleState.Abortable))
                    {
                        ownedCompletion = null;
                        mutationCompletion = null;
                        return false;
                    }

                    if (Interlocked.CompareExchange(
                            ref _lifecycle,
                            Pack(TransactionLifecycleState.Completing) | (lifecycle & MutationCountMask),
                            lifecycle) == lifecycle)
                    {
                        _completionAttempt = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        ownedCompletion = null;
                        mutationCompletion = CreateMutationCompletion(lifecycle);
                        return true;
                    }
                }
            }
        }

        private Task? CreateMutationCompletion(long lifecycle)
        {
            if ((lifecycle & MutationCountMask) == 0)
            {
                return null;
            }

            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _mutationCompletion, completion);

            // The last mutation may have exited between the lifecycle transition and publication.
            if ((Volatile.Read(ref _lifecycle) & MutationCountMask) == 0)
            {
                completion.TrySetResult();
            }

            return completion.Task;
        }

        internal void PublishCompleted()
        {
            lock (_completionGate)
            {
                SetStatePreservingMutationCount(TransactionLifecycleState.Completed);
                TaskCompletionSource? completion = _completionAttempt;
                _completionAttempt = null;
                Volatile.Write(ref _mutationCompletion, null);
                completion?.TrySetResult();
            }
        }

        /// <summary>
        /// Makes the transaction abortable, or the producer fatal, for the produce failures that do so
        /// in <see cref="KafkaProducer{TKey, TValue}"/>: the record is missing from the transaction.
        /// </summary>
        private void OnProduceFailed(Exception exception)
        {
            if (exception is AbortableTransactionException abortable)
            {
                MarkAbortable(abortable);
                return;
            }

            if (!TransactionErrorClassifier.IsUnappendedRecordLoss(exception))
            {
                return;
            }

            ErrorCode errorCode = TransactionErrorClassifier.GetFailedBatchErrorCode(exception);
            if (TransactionErrorClassifier.ClassifyFailedBatch(errorCode) == TransactionErrorClassification.Fatal)
            {
                _producer.CaptureFatalTransactionException(new FatalTransactionException(
                    errorCode,
                    "The producer is in a fatal error state and must be closed.",
                    exception)
                {
                    TransactionalId = _producer._transactionalId
                });
                return;
            }

            MarkAbortable(new AbortableTransactionException(
                errorCode,
                "The current transaction has an abortable error and must be aborted.",
                exception)
            {
                TransactionalId = _producer._transactionalId
            });
        }

        private void MarkAbortable(AbortableTransactionException exception)
        {
            // The first failure is the one later operations report, as in KafkaProducer.
            Interlocked.CompareExchange(ref _abortableException, exception, null);
            while (true)
            {
                long lifecycle = Volatile.Read(ref _lifecycle);
                if (GetState(lifecycle) != TransactionLifecycleState.Active)
                {
                    return;
                }

                long abortable = Pack(TransactionLifecycleState.Abortable) | (lifecycle & MutationCountMask);
                if (Interlocked.CompareExchange(ref _lifecycle, abortable, lifecycle) == lifecycle)
                {
                    return;
                }
            }
        }

        private void SetStatePreservingMutationCount(TransactionLifecycleState state)
        {
            while (true)
            {
                long lifecycle = Volatile.Read(ref _lifecycle);
                if (GetState(lifecycle) == state)
                {
                    return;
                }

                long updated = Pack(state) | (lifecycle & MutationCountMask);
                if (Interlocked.CompareExchange(ref _lifecycle, updated, lifecycle) == lifecycle)
                {
                    return;
                }
            }
        }

        private void ThrowForState(string operation, TransactionLifecycleState state)
        {
            throw ExceptionForState(operation, state);
        }

        private Exception ExceptionForState(string operation, TransactionLifecycleState state)
        {
            if (state == TransactionLifecycleState.Abortable && _abortableException is { } exception)
            {
                return exception;
            }

            return new InvalidOperationException(state switch
            {
                TransactionLifecycleState.Prepared =>
                    $"{operation}: transaction is prepared; only commit or abort is permitted.",
                TransactionLifecycleState.Preparing =>
                    $"{operation}: transaction preparation is already in progress.",
                TransactionLifecycleState.Completing =>
                    $"{operation}: transaction completion is already in progress.",
                TransactionLifecycleState.Completed =>
                    $"{operation}: transaction is already completed.",
                TransactionLifecycleState.Abortable =>
                    $"{operation}: transaction has an abortable error and must be aborted.",
                _ => $"{operation}: transaction is not active."
            });
        }

        private static long Pack(TransactionLifecycleState state)
        {
            return (long)state << 32;
        }

        private static TransactionLifecycleState GetState(long lifecycle)
        {
            return (TransactionLifecycleState)(lifecycle >> 32);
        }

        private enum TransactionLifecycleState : byte
        {
            Active,
            Preparing,
            Prepared,
            Abortable,
            Completing,
            Completed
        }
    }

    private sealed class InMemoryTopicProducer : ITopicProducer<TKey, TValue>
    {
        private readonly InMemoryProducer<TKey, TValue> _producer;

        public InMemoryTopicProducer(InMemoryProducer<TKey, TValue> producer, string topic)
        {
            _producer = producer;
            Topic = topic;
        }

        public string Topic
        {
            get;
        }

        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            return _producer.InitializeAsync(cancellationToken);
        }

        public ValueTask<RecordMetadata> ProduceAsync(
            TKey? key,
            TValue value,
            CancellationToken cancellationToken = default)
        {
            return _producer.ProduceAsync(Topic, key, value, cancellationToken);
        }

        public ValueTask<RecordMetadata> ProduceAsync(
            TKey? key,
            TValue value,
            Headers headers,
            CancellationToken cancellationToken = default)
        {
            return _producer.ProduceAsync(
                new ProducerMessage<TKey, TValue>
                {
                    Topic = Topic,
                    Key = key,
                    Value = value,
                    Headers = headers
                },
                cancellationToken);
        }

        public ValueTask<RecordMetadata> ProduceAsync(
            int partition,
            TKey? key,
            TValue value,
            CancellationToken cancellationToken = default)
        {
            return _producer.ProduceAsync(
                new ProducerMessage<TKey, TValue>
                {
                    Topic = Topic,
                    Partition = partition,
                    Key = key,
                    Value = value
                },
                cancellationToken);
        }

        public ValueTask<RecordMetadata> ProduceAsync(
            TopicProducerMessage<TKey, TValue> message,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(message);
            return _producer.ProduceAsync(
                new ProducerMessage<TKey, TValue>
                {
                    Topic = Topic,
                    Partition = message.Partition,
                    Key = message.Key,
                    Value = message.Value,
                    Headers = message.Headers,
                    Timestamp = message.Timestamp,
                    PreserveTraceHeaders = message.PreserveTraceHeaders
                },
                cancellationToken);
        }

        public ValueTask FireAsync(TKey? key, TValue value)
        {
            return _producer.FireAsync(Topic, key, value);
        }

        public ValueTask FireAsync(TKey? key, TValue value, Headers headers)
        {
            return _producer.FireAsync(
                new ProducerMessage<TKey, TValue>
                {
                    Topic = Topic,
                    Key = key,
                    Value = value,
                    Headers = headers
                });
        }

        public ValueTask FireAsync(
            TKey? key,
            TValue value,
            Action<RecordMetadata, Exception?> deliveryHandler)
        {
            return _producer.FireAsync(
                new ProducerMessage<TKey, TValue>
                {
                    Topic = Topic,
                    Key = key,
                    Value = value
                },
                deliveryHandler);
        }

        public Task<RecordMetadata[]> ProduceAllAsync(
            IEnumerable<(TKey? Key, TValue Value)> messages,
            CancellationToken cancellationToken = default)
        {
            return _producer.ProduceAllAsync(Topic, messages, cancellationToken);
        }

        public Task<RecordMetadata[]> ProduceAllAsync(
            IEnumerable<TopicProducerMessage<TKey, TValue>> messages,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(messages);

            IEnumerable<ProducerMessage<TKey, TValue>> producerMessages = messages.Select(message => new ProducerMessage<TKey, TValue>
            {
                Topic = Topic,
                Partition = message.Partition,
                Key = message.Key,
                Value = message.Value,
                Headers = message.Headers,
                Timestamp = message.Timestamp,
                PreserveTraceHeaders = message.PreserveTraceHeaders
            });

            return _producer.ProduceAllAsync(producerMessages, cancellationToken);
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            return _producer.FlushAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
