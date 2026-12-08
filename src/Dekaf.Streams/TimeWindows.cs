using System.Buffers;
using System.Buffers.Binary;
using Dekaf.Serialization;
using Dekaf.Streams.Internal;

namespace Dekaf.Streams;

/// <summary>Fixed-size time windows aligned to the Unix epoch.</summary>
public sealed class TimeWindows
{
    private TimeWindows(long sizeMs, long advanceMs, long graceMs, bool emitOnClose)
    {
        SizeMs = sizeMs;
        AdvanceMs = advanceMs;
        GraceMs = graceMs;
        IsEmitOnClose = emitOnClose;
    }

    internal long SizeMs
    {
        get;
    }

    internal long AdvanceMs
    {
        get;
    }

    internal long GraceMs
    {
        get;
    }

    /// <summary>Gets the window size.</summary>
    public TimeSpan Size => TimeSpan.FromMilliseconds(SizeMs);

    /// <summary>Gets the interval between window starts.</summary>
    public TimeSpan Advance => TimeSpan.FromMilliseconds(AdvanceMs);

    /// <summary>Gets how long after its end a window still accepts out-of-order records.</summary>
    public TimeSpan Grace => TimeSpan.FromMilliseconds(GraceMs);

    /// <summary>Gets whether a window's result is forwarded once, when the window closes.</summary>
    public bool IsEmitOnClose
    {
        get;
    }

    /// <summary>Creates non-overlapping windows of <paramref name="size"/>.</summary>
    public static TimeWindows Tumbling(TimeSpan size)
    {
        return Hopping(size, size);
    }

    /// <summary>Creates windows of <paramref name="size"/> that start every <paramref name="advance"/>.</summary>
    public static TimeWindows Hopping(TimeSpan size, TimeSpan advance)
    {
        long sizeMs = (long)size.TotalMilliseconds;
        long advanceMs = (long)advance.TotalMilliseconds;
        ArgumentOutOfRangeException.ThrowIfLessThan(sizeMs, 1, nameof(size));
        ArgumentOutOfRangeException.ThrowIfLessThan(advanceMs, 1, nameof(advance));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(advanceMs, sizeMs, nameof(advance));
        return new TimeWindows(sizeMs, advanceMs, graceMs: 0, emitOnClose: false);
    }

    /// <summary>Accepts out-of-order records for <paramref name="grace"/> after a window ends.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="grace"/> is negative.</exception>
    public TimeWindows WithGrace(TimeSpan grace)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(grace, TimeSpan.Zero);

        long graceMs = (long)grace.TotalMilliseconds;
        return new TimeWindows(SizeMs, AdvanceMs, graceMs, IsEmitOnClose);
    }

    /// <summary>Forwards each window's result once, when the window closes, instead of on every update.</summary>
    public TimeWindows EmitOnClose()
    {
        return new(SizeMs, AdvanceMs, GraceMs, emitOnClose: true);
    }
}

/// <summary>Creates serdes for <see cref="Windowed{TKey}"/> keys.</summary>
public static class WindowedSerde
{
    /// <summary>
    /// Creates a serde that writes the key followed by the window start as a big-endian 64-bit integer,
    /// the format of the Java time-windowed serde.
    /// </summary>
    /// <param name="keySerde">The serde of the inner key.</param>
    /// <param name="windowSize">The window size, used to compute the window end when reading.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="windowSize"/> is less than one millisecond.</exception>
    public static ISerde<Windowed<TKey>> Create<TKey>(ISerde<TKey> keySerde, TimeSpan windowSize)
    {
        ArgumentNullException.ThrowIfNull(keySerde);
        long sizeMs = (long)windowSize.TotalMilliseconds;
        ArgumentOutOfRangeException.ThrowIfLessThan(sizeMs, 1, nameof(windowSize));

        if (keySerde is IRecordHeaderDeserializer<TKey>)
        {
            return new HeaderReadingSerde<TKey>(keySerde, sizeMs);
        }

        return SerdeForwarding.CanPrepare(keySerde, keySerde)
            ? new PreparingSerde<TKey>(keySerde, sizeMs)
            : new Serde<TKey>(keySerde, sizeMs);
    }

    private class Serde<TKey>(ISerde<TKey> inner, long sizeMs)
        : ISerde<Windowed<TKey>>, IRecordHeaderSerializer, IRecordHeaderDeserializer
    {
        protected ISerde<TKey> Inner => inner;

        bool IRecordHeaderSerializer.ProducesRecordHeaders => inner is IRecordHeaderSerializer { ProducesRecordHeaders: true };

        bool IRecordHeaderDeserializer.ConsumesRecordHeaders => inner is IRecordHeaderDeserializer { ConsumesRecordHeaders: true };

        public void Serialize<TWriter>(Windowed<TKey> value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
#if NET9_0_OR_GREATER
            , allows ref struct
#endif
        {
            inner.Serialize(value.Key, ref destination, context);
            WriteStart(value.Start, ref destination);
        }

        public Windowed<TKey> Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            (ReadOnlyMemory<byte> key, long start) = Split(data);
            return ToWindowed(inner.Deserialize(key, context), start);
        }

        protected static void WriteStart<TWriter>(long start, ref TWriter destination)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            BinaryPrimitives.WriteInt64BigEndian(destination.GetSpan(sizeof(long)), start);
            destination.Advance(sizeof(long));
        }

        protected Windowed<TKey> ToWindowed(TKey key, long start)
        {
            return new Windowed<TKey>(key, start, start + sizeMs);
        }

        /// <summary>Splits a windowed key into the inner key and the window start, and checks the start.</summary>
        protected (ReadOnlyMemory<byte> Key, long Start) Split(ReadOnlyMemory<byte> data)
        {
            if (data.Length < sizeof(long))
            {
                throw new StreamsException("A windowed key must end with an 8-byte window start.");
            }

            int keyLength = data.Length - sizeof(long);
            long start = BinaryPrimitives.ReadInt64BigEndian(data.Span[keyLength..]);

            if (sizeMs > 0 && start > long.MaxValue - sizeMs)
            {
                throw new StreamsException("The window end exceeds the maximum 64-bit timestamp.");
            }

            return (data[..keyLength], start);
        }
    }

    /// <summary>Passes preparation on to the inner serde, with the inner key.</summary>
    private class PreparingSerde<TKey>(ISerde<TKey> inner, long sizeMs)
        : Serde<TKey>(inner, sizeMs),
            IAsyncSerializerPreparationAdmission<Windowed<TKey>>,
            IPreparedSerializer<Windowed<TKey>>,
            IAsyncDeserializerPreparer<Windowed<TKey>>,
            IAsyncDeserializerPreparationRequirement
    {
        bool IAsyncDeserializerPreparationRequirement.RequiresPreparation => SerdeForwarding.PreparerOf(Inner) is not null;

        public ValueTask PrepareAsync(
            Windowed<TKey> value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return SerdeForwarding.PrepareAsync(Inner, value.Key, context, cancellationToken);
        }

        ValueTask<SerializerPreparationAdmission> IAsyncSerializerPreparationAdmission<Windowed<TKey>>.PrepareForSerializationAsync(
            Windowed<TKey> value,
            SerializationContext context,
            CancellationToken cancellationToken)
        {
            return SerdeForwarding.PrepareForSerializationAsync(Inner, value.Key, context, cancellationToken);
        }

        bool IPreparedSerializer<Windowed<TKey>>.TrySerializePrepared<TWriter>(
            Windowed<TKey> value,
            ref TWriter destination,
            SerializationContext context)
        {
            if (!SerdeForwarding.TrySerializePrepared(Inner, value.Key, ref destination, context))
            {
                return false;
            }

            WriteStart(value.Start, ref destination);
            return true;
        }

        void IAsyncSerializerPreparationAdmission<Windowed<TKey>>.SerializePrepared<TWriter>(
            Windowed<TKey> value,
            ref TWriter destination,
            SerializationContext context,
            in SerializerPreparationAdmission admission)
        {
            SerdeForwarding.SerializePrepared(Inner, value.Key, ref destination, context, in admission);
            WriteStart(value.Start, ref destination);
        }

        bool IAsyncDeserializerPreparer<Windowed<TKey>>.TryDeserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            out Windowed<TKey> value)
        {
            if (Inner is not IAsyncDeserializerPreparer<TKey> preparer)
            {
                value = Deserialize(data, context);
                return true;
            }

            (ReadOnlyMemory<byte> keyData, long start) = Split(data);
            if (preparer.TryDeserialize(keyData, context, out TKey key))
            {
                value = ToWindowed(key, start);
                return true;
            }

            value = default;
            return false;
        }

        ValueTask IAsyncDeserializerPreparer<Windowed<TKey>>.PrepareAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken)
        {
            return Inner is IAsyncDeserializerPreparer<TKey> preparer
                ? preparer.PrepareAsync(Split(data).Key, context, cancellationToken)
                : default;
        }
    }

    /// <summary>Passes the consumer's indexed record headers on to the inner serde, with the inner key.</summary>
    private sealed class HeaderReadingSerde<TKey>(ISerde<TKey> inner, long sizeMs)
        : PreparingSerde<TKey>(inner, sizeMs),
            IRecordHeaderDeserializer<Windowed<TKey>>,
            IRecordHeaderAsyncDeserializerPreparer<Windowed<TKey>>,
            ICallerOwnedHeaderDeserializer<Windowed<TKey>>,
            IRecordHeaderRoutingProvider
    {
        void IRecordHeaderRoutingProvider.CollectHeaderNames(List<string> names)
        {
            (Inner as IRecordHeaderRoutingProvider)?.CollectHeaderNames(names);
        }

        Windowed<TKey> IRecordHeaderDeserializer<Windowed<TKey>>.Deserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            in RecordHeaderRoutingLookup headers)
        {
            (ReadOnlyMemory<byte> key, long start) = Split(data);
            return ToWindowed(RecordHeaderDeserializer.DeserializeChild(Inner, key, context, in headers), start);
        }

        Windowed<TKey> ICallerOwnedHeaderDeserializer<Windowed<TKey>>.DeserializeCallerOwned(
            ReadOnlyMemory<byte> data,
            SerializationContext context)
        {
            (ReadOnlyMemory<byte> key, long start) = Split(data);
            return ToWindowed(RecordHeaderDeserializer.DeserializeCallerOwned(Inner, key, context), start);
        }

        bool IRecordHeaderAsyncDeserializerPreparer<Windowed<TKey>>.TryDeserialize(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            in RecordHeaderRoutingLookup headers,
            out Windowed<TKey> value)
        {
            (ReadOnlyMemory<byte> keyData, long start) = Split(data);
            if (DeserializerPreparation.TryDeserialize(Inner, keyData, context, in headers, out TKey key))
            {
                value = ToWindowed(key, start);
                return true;
            }

            value = default;
            return false;
        }

        ValueTask IRecordHeaderAsyncDeserializerPreparer<Windowed<TKey>>.PrepareAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            RecordHeaderRoutingLookup headers,
            CancellationToken cancellationToken)
        {
            return DeserializerPreparation.PrepareAsync(Inner, Split(data).Key, context, headers, cancellationToken);
        }
    }
}
