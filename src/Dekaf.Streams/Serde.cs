using System.Buffers;
using Dekaf.Serialization;
using Dekaf.Streams.Internal;

namespace Dekaf.Streams;

/// <summary>Creates serdes from a separate serializer and deserializer.</summary>
public static class Serde
{
    /// <summary>
    /// Combines a serializer and a deserializer, for example those of a Schema Registry format, into the
    /// serde that a topology needs for topics and stores it both reads and writes.
    /// </summary>
    /// <remarks>The serde does not dispose <paramref name="serializer"/> or <paramref name="deserializer"/>.</remarks>
    public static ISerde<T> Create<T>(ISerializer<T> serializer, IDeserializer<T> deserializer)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(deserializer);

        if (deserializer is IRecordHeaderDeserializer<T>)
        {
            return new HeaderReadingSerde<T>(serializer, deserializer);
        }

        return SerdeForwarding.CanPrepare(serializer, deserializer)
            ? new PreparingSerde<T>(serializer, deserializer)
            : new CombinedSerde<T>(serializer, deserializer);
    }

    private class CombinedSerde<T>(ISerializer<T> serializer, IDeserializer<T> deserializer)
        : ISerde<T>, IRecordHeaderSerializer, IRecordHeaderDeserializer
    {
        protected ISerializer<T> Serializer => serializer;

        protected IDeserializer<T> Deserializer => deserializer;

        bool IRecordHeaderSerializer.ProducesRecordHeaders => serializer is IRecordHeaderSerializer { ProducesRecordHeaders: true };

        bool IRecordHeaderDeserializer.ConsumesRecordHeaders => deserializer is IRecordHeaderDeserializer { ConsumesRecordHeaders: true };

        public void Serialize<TWriter>(T value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            serializer.Serialize(value, ref destination, context);
        }

        public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return deserializer.Deserialize(data, context);
        }
    }

    private class PreparingSerde<T>(ISerializer<T> serializer, IDeserializer<T> deserializer)
        : CombinedSerde<T>(serializer, deserializer),
            IAsyncSerializerPreparationAdmission<T>,
            IPreparedSerializer<T>,
            IAsyncDeserializerPreparer<T>,
            IAsyncDeserializerPreparationRequirement
    {
        bool IAsyncDeserializerPreparationRequirement.RequiresPreparation => SerdeForwarding.PreparerOf(Deserializer) is not null;

        public ValueTask PrepareAsync(T value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            return SerdeForwarding.PrepareAsync(Serializer, value, context, cancellationToken);
        }

        ValueTask<SerializerPreparationAdmission> IAsyncSerializerPreparationAdmission<T>.PrepareForSerializationAsync(
            T value,
            SerializationContext context,
            CancellationToken cancellationToken)
        {
            return SerdeForwarding.PrepareForSerializationAsync(Serializer, value, context, cancellationToken);
        }

        bool IPreparedSerializer<T>.TrySerializePrepared<TWriter>(
            T value,
            ref TWriter destination,
            SerializationContext context)
        {
            return SerdeForwarding.TrySerializePrepared(Serializer, value, ref destination, context);
        }

        void IAsyncSerializerPreparationAdmission<T>.SerializePrepared<TWriter>(
            T value,
            ref TWriter destination,
            SerializationContext context,
            in SerializerPreparationAdmission admission)
        {
            SerdeForwarding.SerializePrepared(Serializer, value, ref destination, context, in admission);
        }

        bool IAsyncDeserializerPreparer<T>.TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out T value)
        {
            if (Deserializer is IAsyncDeserializerPreparer<T> preparer)
            {
                return preparer.TryDeserialize(data, context, out value);
            }

            value = Deserializer.Deserialize(data, context);
            return true;
        }

        ValueTask IAsyncDeserializerPreparer<T>.PrepareAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken)
        {
            return Deserializer is IAsyncDeserializerPreparer<T> preparer
                ? preparer.PrepareAsync(data, context, cancellationToken)
                : default;
        }
    }

    /// <summary>Passes the consumer's indexed record headers on to the deserializer.</summary>
    private sealed class HeaderReadingSerde<T>(ISerializer<T> serializer, IDeserializer<T> deserializer)
        : PreparingSerde<T>(serializer, deserializer),
            IRecordHeaderDeserializer<T>,
            IRecordHeaderAsyncDeserializerPreparer<T>,
            ICallerOwnedHeaderDeserializer<T>,
            IRecordHeaderRoutingProvider
    {
        void IRecordHeaderRoutingProvider.CollectHeaderNames(List<string> names)
        {
            (Deserializer as IRecordHeaderRoutingProvider)?.CollectHeaderNames(names);
        }

        T IRecordHeaderDeserializer<T>.Deserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            in RecordHeaderRoutingLookup headers)
        {
            return RecordHeaderDeserializer.DeserializeChild(Deserializer, data, context, in headers);
        }

        T ICallerOwnedHeaderDeserializer<T>.DeserializeCallerOwned(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return RecordHeaderDeserializer.DeserializeCallerOwned(Deserializer, data, context);
        }

        bool IRecordHeaderAsyncDeserializerPreparer<T>.TryDeserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            in RecordHeaderRoutingLookup headers,
            out T value)
        {
            return DeserializerPreparation.TryDeserialize(Deserializer, data, context, in headers, out value);
        }

        ValueTask IRecordHeaderAsyncDeserializerPreparer<T>.PrepareAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            RecordHeaderRoutingLookup headers,
            CancellationToken cancellationToken)
        {
            return DeserializerPreparation.PrepareAsync(Deserializer, data, context, headers, cancellationToken);
        }
    }
}
