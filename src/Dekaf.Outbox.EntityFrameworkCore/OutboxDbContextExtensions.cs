using Dekaf.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Dekaf.Outbox.EntityFrameworkCore;

/// <summary>
/// Enqueue-side helpers: add outbox rows inside the same transaction as the business write.
/// </summary>
public static class OutboxDbContextExtensions
{
    /// <summary>
    /// Adds a pre-built outbox message to the context. It is inserted when the surrounding
    /// <c>SaveChanges</c> commits, atomically with the business entities in the same
    /// transaction.
    /// </summary>
    public static void AddOutboxMessage(this DbContext context, OutboxMessage message)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(message);
        context.Set<OutboxMessage>().Add(message);
    }

    /// <summary>
    /// Serializes and adds an outbox message in one call. See
    /// <see cref="OutboxMessage.Create{TKey, TValue}"/> for parameter semantics.
    /// </summary>
    /// <remarks>
    /// Use <see cref="AddOutboxMessageAsync{TKey, TValue}"/> with a serializer that implements
    /// <see cref="IAsyncSerializerPreparer{T}"/>, such as a Schema Registry serializer. Unless it is
    /// already prepared, that serializer can block the calling thread on a network request here, or
    /// throw when it resolves its subject asynchronously.
    /// </remarks>
    /// <returns>The created row, e.g. to read its <see cref="OutboxMessage.MessageId"/>.</returns>
    public static OutboxMessage AddOutboxMessage<TKey, TValue>(
        this DbContext context,
        string topic,
        TKey? key,
        TValue? value,
        ISerializer<TKey> keySerializer,
        ISerializer<TValue> valueSerializer,
        Headers? headers = null,
        int bucketCount = OutboxRelayOptions.DefaultBucketCount,
        int? partition = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var message = OutboxMessage.Create(
            topic, key, value, keySerializer, valueSerializer, headers, bucketCount, partition);
        context.Set<OutboxMessage>().Add(message);
        return message;
    }

    /// <summary>
    /// Prepares the serializers, then serializes and adds an outbox message in one call. See
    /// <see cref="OutboxMessage.CreateAsync{TKey, TValue}"/> for parameter semantics.
    /// </summary>
    /// <remarks>
    /// <para>Call this before you start a database transaction explicitly. Preparation can make a
    /// network request, which would otherwise hold the transaction open. The row is only tracked
    /// here; <c>SaveChanges</c> inserts it.</para>
    /// <para>No row is added when preparation or serialization fails or is cancelled. Await the
    /// result before using the context again, as for any asynchronous <see cref="DbContext"/>
    /// operation.</para>
    /// </remarks>
    /// <returns>The created row, e.g. to read its <see cref="OutboxMessage.MessageId"/>.</returns>
    public static ValueTask<OutboxMessage> AddOutboxMessageAsync<TKey, TValue>(
        this DbContext context,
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
        ArgumentNullException.ThrowIfNull(context);

        return AddAsync(
            context,
            OutboxMessage.CreateAsync(
                topic, key, value, keySerializer, valueSerializer, headers, bucketCount, partition, cancellationToken));

        static async ValueTask<OutboxMessage> AddAsync(DbContext context, ValueTask<OutboxMessage> creation)
        {
            OutboxMessage message = await creation.ConfigureAwait(false);
            context.Set<OutboxMessage>().Add(message);
            return message;
        }
    }
}
