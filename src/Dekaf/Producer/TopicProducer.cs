using Dekaf.Serialization;

namespace Dekaf.Producer;

/// <summary>
/// A producer bound to a specific topic that wraps an <see cref="IKafkaProducer{TKey, TValue}"/>.
/// </summary>
/// <remarks>
/// <para>This implementation delegates all operations to the underlying producer, embedding the
/// topic in each call. When <c>ownsProducer</c> is true (created via builder), disposal disposes
/// the underlying producer. When false (created via <see cref="IKafkaProducer{TKey, TValue}.ForTopic"/>),
/// the underlying producer is left intact.</para>
/// </remarks>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
internal sealed class TopicProducer<TKey, TValue> : ITopicProducer<TKey, TValue>
{
    private readonly IKafkaProducer<TKey, TValue> _producer;
    private readonly bool _ownsProducer;
    private int _disposed; // 0 = not disposed, 1 = disposed (for atomic CAS)

    /// <summary>
    /// Creates a new topic producer.
    /// </summary>
    /// <param name="producer">The underlying producer to delegate to.</param>
    /// <param name="topic">The topic to bind to.</param>
    /// <param name="ownsProducer">If true, this topic producer will dispose the underlying producer on disposal.</param>
    internal TopicProducer(IKafkaProducer<TKey, TValue> producer, string topic, bool ownsProducer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(topic);

        _producer = producer;
        Topic = topic;
        _ownsProducer = ownsProducer;
    }

    /// <inheritdoc />
    public string Topic
    {
        get;
    }

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _producer.InitializeAsync(cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<RecordMetadata> ProduceAsync(
        TKey? key,
        TValue value,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _producer.ProduceAsync(Topic, key, value, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<RecordMetadata> ProduceAsync(
        TKey? key,
        TValue value,
        Headers headers,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _producer.ProduceAsync(Topic, key, value, headers, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<RecordMetadata> ProduceAsync(
        int partition,
        TKey? key,
        TValue value,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_producer is IProducerFastPath<TKey, TValue> fastPath)
        {
            return fastPath.ProduceAsync(Topic, key, value, headers: null, partition: partition, timestamp: null, cancellationToken);
        }

        return _producer.ProduceAsync(new ProducerMessage<TKey, TValue>
        {
            Topic = Topic,
            Partition = partition,
            Key = key,
            Value = value
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<RecordMetadata> ProduceAsync(
        TopicProducerMessage<TKey, TValue> message,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(message);

        if (_producer is KafkaProducer<TKey, TValue> native)
        {
            return native.ProduceFieldsAsync(Topic, message.Key, message.Value, message.Headers,
                message.Partition, message.Timestamp, message.PreserveTraceHeaders, cancellationToken);
        }

        if (!message.PreserveTraceHeaders && _producer is IProducerFastPath<TKey, TValue> fastPath)
        {
            return fastPath.ProduceAsync(
                Topic,
                message.Key,
                message.Value,
                message.Headers,
                message.Partition,
                message.Timestamp,
                cancellationToken);
        }

        return _producer.ProduceAsync(new ProducerMessage<TKey, TValue>
        {
            Topic = Topic,
            Key = message.Key,
            Value = message.Value,
            Headers = message.Headers,
            Partition = message.Partition,
            Timestamp = message.Timestamp,
            PreserveTraceHeaders = message.PreserveTraceHeaders
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask FireAsync(TKey? key, TValue value)
    {
        ThrowIfDisposed();
        return _producer.FireAsync(Topic, key, value);
    }

    /// <inheritdoc />
    public ValueTask FireAsync(TKey? key, TValue value, Headers headers)
    {
        ThrowIfDisposed();
        return _producer.FireAsync(new ProducerMessage<TKey, TValue> { Topic = Topic, Key = key, Value = value, Headers = headers });
    }

    /// <inheritdoc />
    public ValueTask FireAsync(TKey? key, TValue value, Action<RecordMetadata, Exception?> deliveryHandler)
    {
        ThrowIfDisposed();
        return _producer.FireAsync(new ProducerMessage<TKey, TValue> { Topic = Topic, Key = key, Value = value }, deliveryHandler);
    }

    /// <inheritdoc />
    public Task<RecordMetadata[]> ProduceAllAsync(
        IEnumerable<(TKey? Key, TValue Value)> messages,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(messages);
        return _producer.ProduceAllAsync(Topic, messages, cancellationToken);
    }

    /// <inheritdoc />
    public Task<RecordMetadata[]> ProduceAllAsync(
        IEnumerable<TopicProducerMessage<TKey, TValue>> messages,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(messages);

        if (_producer is IProducerFastPath<TKey, TValue> fastPath)
        {
            return fastPath.ProduceAllAsync(Topic, messages, cancellationToken);
        }

        // Convert TopicProducerMessage to ProducerMessage with embedded topic
        IEnumerable<ProducerMessage<TKey, TValue>> producerMessages = messages.Select(m => new ProducerMessage<TKey, TValue>
        {
            Topic = Topic,
            Key = m.Key,
            Value = m.Value,
            Headers = m.Headers,
            Partition = m.Partition,
            Timestamp = m.Timestamp,
            PreserveTraceHeaders = m.PreserveTraceHeaders
        });

        return _producer.ProduceAllAsync(producerMessages, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _producer.FlushAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Atomically set disposed flag - only first caller proceeds
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return;
        }

        if (_ownsProducer)
        {
            await _producer.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal IKafkaProducer<TKey, TValue> GetProducer()
    {
        ThrowIfDisposed();
        return _producer;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(TopicProducer<TKey, TValue>));
        }
    }
}
