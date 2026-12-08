using System.Buffers;
using System.Diagnostics;
using Dekaf.Diagnostics;
using Dekaf.Serialization;

namespace Dekaf.Outbox;

/// <summary>
/// A single outbox row: one Kafka record captured in the application's database transaction,
/// awaiting publication by the outbox relay.
/// </summary>
/// <remarks>
/// <para>Key and value are stored pre-serialized. Serialization happens once, on the enqueue
/// side inside the application's own transaction; the relay is a byte pass-through and never
/// re-serializes.</para>
/// <para>The class is not sealed so stores can attach a native storage identifier
/// (a document id, a sort key, an etag) on a subclass: the relay hands the same instances
/// returned by <see cref="IOutboxStore.GetNextBatchAsync"/> back to
/// <see cref="IOutboxStore.MarkPublishedAsync"/>, so a subclassing store can downcast to
/// recover its identifier.</para>
/// </remarks>
public class OutboxMessage
{
    /// <summary>
    /// Ordering value used by relational stores (typically a database identity column):
    /// unique and ascending within the outbox table, determining submission order within a
    /// bucket. Stores that maintain enqueue order by other means (a time-ordered document
    /// id, a sequence field on a subclass) may leave this zero - the relay never reads it.
    /// </summary>
    public long Id
    {
        get; init;
    }

    /// <summary>
    /// Stable unique identifier assigned at enqueue time. Stamped onto the published record
    /// as a header so consumers can deduplicate redeliveries (at-least-once semantics).
    /// </summary>
    public required Guid MessageId
    {
        get; init;
    }

    /// <summary>
    /// Ordering bucket computed from the record key via <see cref="OutboxBucket.Compute(byte[], Guid, int)"/>.
    /// Each bucket has a single publishing relay at any time, so records that share a key
    /// (and therefore a bucket) are submitted in enqueue order. Partial failures can change
    /// consumer-observed order when retained rows are retried.
    /// </summary>
    public required int Bucket
    {
        get; init;
    }

    /// <summary>
    /// The topic to publish to.
    /// </summary>
    public required string Topic
    {
        get; init;
    }

    /// <summary>
    /// Pre-serialized record key, or null for a keyless record.
    /// </summary>
    public byte[]? Key
    {
        get; init;
    }

    /// <summary>
    /// Pre-serialized record value, or null for a tombstone.
    /// </summary>
    public byte[]? Value
    {
        get; init;
    }

    /// <summary>
    /// Record headers serialized with <see cref="OutboxHeaderCodec"/>, or null for none.
    /// </summary>
    public byte[]? Headers
    {
        get; init;
    }

    /// <summary>
    /// Optional explicit partition. When null the producer's partitioner chooses from the key.
    /// </summary>
    public int? Partition
    {
        get; init;
    }

    /// <summary>
    /// Enqueue time. Deliberately not used as the published record's timestamp: a record
    /// stamped with an old enqueue time after a long backlog could land already past a
    /// CreateTime topic's retention and be deleted before consumers read it. Enqueuers
    /// that need the enqueue time downstream should carry it as a record header.
    /// </summary>
    public required DateTimeOffset CreatedAtUtc
    {
        get; init;
    }

    /// <summary>
    /// Creates an outbox message by serializing the key and value with Dekaf serializers.
    /// Call this inside the same database transaction as the business write, then hand the
    /// result to the outbox store (e.g. <c>DbContext.AddOutboxMessage</c>).
    /// </summary>
    /// <remarks>
    /// <para>This method does not call <see cref="IAsyncSerializerPreparer{T}.PrepareAsync"/>. Use
    /// <see cref="CreateAsync{TKey, TValue}"/> with a serializer that implements
    /// <see cref="IAsyncSerializerPreparer{T}"/>, such as a Schema Registry serializer. Unless it is
    /// already prepared, that serializer can block the calling thread on a network request here, or
    /// throw when it resolves its subject asynchronously.</para>
    /// <para>When <see cref="Activity.Current"/> is a W3C activity and <paramref name="headers"/>
    /// carries no <c>traceparent</c>, its trace context is stored as <c>traceparent</c> and
    /// <c>tracestate</c> headers. The relay restores that context as the parent of the
    /// publish, so the trace runs from the enqueuing request to the consumer. The caller's
    /// <paramref name="headers"/> instance is never modified.</para>
    /// </remarks>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="topic">The topic to publish to.</param>
    /// <param name="key">The record key; null produces a keyless record.</param>
    /// <param name="value">The record value; null produces a tombstone.</param>
    /// <param name="keySerializer">Serializer for the key.</param>
    /// <param name="valueSerializer">Serializer for the value.</param>
    /// <param name="headers">Optional record headers.</param>
    /// <param name="bucketCount">Bucket count; must match <see cref="OutboxRelayOptions.BucketCount"/> on the relay.</param>
    /// <param name="partition">Optional explicit partition.</param>
    public static OutboxMessage Create<TKey, TValue>(
        string topic,
        TKey? key,
        TValue? value,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        Headers? headers = null,
        int bucketCount = OutboxRelayOptions.DefaultBucketCount,
        int? partition = null)
    {
        ValidateArguments(topic, keySerializer, valueSerializer, bucketCount);

        Activity? traceActivity = GetTraceActivity(headers);
        headers = CopyHeadersIfWritten(key, value, keySerializer, valueSerializer, headers, traceActivity);

        byte[]? keyBytes = SerializeComponent(topic, key, keySerializer, headers, SerializationComponent.Key);
        byte[]? valueBytes = SerializeComponent(topic, value, valueSerializer, headers, SerializationComponent.Value);

        return Build(topic, keyBytes, valueBytes, headers, traceActivity, bucketCount, partition);
    }

    /// <summary>
    /// Creates an outbox message like <see cref="Create{TKey, TValue}"/>, but first awaits
    /// <see cref="IAsyncSerializerPreparer{T}.PrepareAsync"/> for a key or value serializer that
    /// implements <see cref="IAsyncSerializerPreparer{T}"/>, such as a Schema Registry serializer.
    /// </summary>
    /// <remarks>
    /// <para>Call this before the database transaction starts, then store the result inside the
    /// transaction. Preparation can make a network request, which would otherwise hold the
    /// transaction open.</para>
    /// <para>Preparation is skipped for a null key or value. Headers, bucket and trace context are
    /// the same as for <see cref="Create{TKey, TValue}"/>; the trace context is that of
    /// <see cref="Activity.Current"/> when this method is called.</para>
    /// </remarks>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">Value type.</typeparam>
    /// <param name="topic">The topic to publish to.</param>
    /// <param name="key">The record key; null produces a keyless record.</param>
    /// <param name="value">The record value; null produces a tombstone.</param>
    /// <param name="keySerializer">Serializer for the key.</param>
    /// <param name="valueSerializer">Serializer for the value.</param>
    /// <param name="headers">Optional record headers.</param>
    /// <param name="bucketCount">Bucket count; must match <see cref="OutboxRelayOptions.BucketCount"/> on the relay.</param>
    /// <param name="partition">Optional explicit partition.</param>
    /// <param name="cancellationToken">A token to cancel the preparation.</param>
    public static ValueTask<OutboxMessage> CreateAsync<TKey, TValue>(
        string topic,
        TKey? key,
        TValue? value,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        Headers? headers = null,
        int bucketCount = OutboxRelayOptions.DefaultBucketCount,
        int? partition = null,
        CancellationToken cancellationToken = default)
    {
        ValidateArguments(topic, keySerializer, valueSerializer, bucketCount);

        return CreateCoreAsync(
            topic, key, value, keySerializer, valueSerializer, headers, bucketCount, partition, cancellationToken);
    }

    private static async ValueTask<OutboxMessage> CreateCoreAsync<TKey, TValue>(
        string topic,
        TKey? key,
        TValue? value,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        Headers? headers,
        int bucketCount,
        int? partition,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Activity? traceActivity = GetTraceActivity(headers);
        headers = CopyHeadersIfWritten(key, value, keySerializer, valueSerializer, headers, traceActivity);

        byte[]? keyBytes = await SerializeComponentAsync(
            topic, key, keySerializer, headers, SerializationComponent.Key, cancellationToken).ConfigureAwait(false);
        byte[]? valueBytes = await SerializeComponentAsync(
            topic, value, valueSerializer, headers, SerializationComponent.Value, cancellationToken).ConfigureAwait(false);

        return Build(topic, keyBytes, valueBytes, headers, traceActivity, bucketCount, partition);
    }

    private static void ValidateArguments<TKey, TValue>(
        string topic, ISerializer<TKey> keySerializer, ISerializer<TValue> valueSerializer, int bucketCount)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        ArgumentNullException.ThrowIfNull(keySerializer);
        ArgumentNullException.ThrowIfNull(valueSerializer);
        ArgumentOutOfRangeException.ThrowIfLessThan(bucketCount, 1);
    }

    private static Activity? GetTraceActivity(Headers? headers)
    {
        return Activity.Current is { IdFormat: ActivityIdFormat.W3C } current
            && headers?.GetFirst(TraceContextPropagator.TraceparentHeader) is null
                ? current
                : null;
    }

    private static Headers? CopyHeadersIfWritten<TKey, TValue>(
        TKey? key,
        TValue? value,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        Headers? headers,
        Activity? traceActivity)
    {
        if (traceActivity is not null
            || key is not null
            && keySerializer is IRecordHeaderSerializer { ProducesRecordHeaders: true }
            || value is not null
            && valueSerializer is IRecordHeaderSerializer { ProducesRecordHeaders: true })
        {
            return headers is null ? new Headers() : new Headers(headers);
        }

        return headers;
    }

    private static OutboxMessage Build(
        string topic,
        byte[]? key,
        byte[]? value,
        Headers? headers,
        Activity? traceActivity,
        int bucketCount,
        int? partition)
    {
        if (traceActivity is not null)
        {
            AddTraceContext(headers!, traceActivity);
        }

        var messageId = Guid.NewGuid();
        return new OutboxMessage
        {
            MessageId = messageId,
            Bucket = OutboxBucket.Compute(key, messageId, bucketCount, partition),
            Topic = topic,
            Key = key,
            Value = value,
            Headers = OutboxHeaderCodec.Encode(headers),
            Partition = partition,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static void AddTraceContext(Headers headers, Activity activity)
    {
        headers.Add(TraceContextPropagator.TraceparentHeader, activity.Id!);
        if (!string.IsNullOrEmpty(activity.TraceStateString))
        {
            headers.Add(TraceContextPropagator.TracestateHeader, activity.TraceStateString!);
        }
    }

    private static byte[]? SerializeComponent<T>(
        string topic, T? value, ISerializer<T> serializer, Headers? headers, SerializationComponent component)
    {
        if (value is null)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        var context = new SerializationContext
        {
            Topic = topic,
            Component = component,
            Headers = headers
        };
        serializer.Serialize(value, ref buffer, context);
        return buffer.WrittenSpan.ToArray();
    }

    private static async ValueTask<byte[]?> SerializeComponentAsync<T>(
        string topic,
        T? value,
        ISerializer<T> serializer,
        Headers? headers,
        SerializationComponent component,
        CancellationToken cancellationToken)
    {
        if (value is null)
        {
            return null;
        }

        var context = new SerializationContext
        {
            Topic = topic,
            Component = component,
            Headers = headers
        };

        if (serializer is IAsyncSerializerPreparationAdmission<T> admissionSerializer)
        {
            // Serialize with the exact schema that was prepared, as the producer does. The
            // serializer's cache entry can be invalidated between the two steps.
            SerializerPreparationAdmission admission = await admissionSerializer
                .PrepareForSerializationAsync(value, context, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (admission.IsPrepared)
            {
                var buffer = new ArrayBufferWriter<byte>();
                admissionSerializer.SerializePrepared(value, ref buffer, context, in admission);
                return buffer.WrittenSpan.ToArray();
            }
        }
        else if (serializer is IAsyncSerializerPreparer<T> preparer)
        {
            await preparer.PrepareAsync(value, context, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return SerializeComponent(topic, value, serializer, headers, component);
    }
}
