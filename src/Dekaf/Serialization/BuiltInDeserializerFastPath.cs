using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Dekaf.Serialization;

/// <summary>
/// Inline decoding for the built-in deserializers that ignore <see cref="SerializationContext"/>:
/// <see cref="Serializers.RawBytes"/>, <see cref="Serializers.Ignore"/>, <see cref="Serializers.String"/>,
/// <see cref="Serializers.Int32"/> and <see cref="Serializers.Int64"/>. The consumer resolves
/// <see cref="IsBuiltIn{T}"/> once at construction; per record, the type checks fold away for
/// value-type instantiations.
/// </summary>
internal static class BuiltInDeserializerFastPath
{
    /// <summary>
    /// True when <paramref name="deserializer"/> is one of the shared built-in instances for
    /// exactly <typeparamref name="T"/>, so <see cref="TryDeserialize{T}"/> produces the same value.
    /// </summary>
    internal static bool IsBuiltIn<T>(IDeserializer<T>? deserializer)
    {
        if (deserializer is null)
        {
            return false;
        }

        return typeof(T) == typeof(ReadOnlyMemory<byte>) && ReferenceEquals(deserializer, Serializers.RawBytes)
               || typeof(T) == typeof(Ignore) && ReferenceEquals(deserializer, Serializers.Ignore)
               || typeof(T) == typeof(string) && ReferenceEquals(deserializer, Serializers.String)
               || typeof(T) == typeof(int) && ReferenceEquals(deserializer, Serializers.Int32)
               || typeof(T) == typeof(long) && ReferenceEquals(deserializer, Serializers.Int64);
    }

    /// <summary>
    /// Decodes a key. A null key is <see langword="default"/> without a deserializer call, as in
    /// the eager <see cref="Dekaf.Consumer.ConsumeResult{TKey, TValue}"/> constructor.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryDeserializeKey<T>(ReadOnlyMemory<byte> data, bool isNull, out T? value)
    {
        if (isNull)
        {
            value = default;
            return true;
        }

        return TryDeserialize(data, out value!);
    }

    /// <summary>
    /// Decodes <paramref name="data"/> as the built-in deserializer for <typeparamref name="T"/> would.
    /// Returns false for input that deserializer rejects (a short integer), so the caller can run
    /// the deserializer itself and report the failure with its usual key or value origin.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryDeserialize<T>(ReadOnlyMemory<byte> data, out T value)
    {
        if (typeof(T) == typeof(ReadOnlyMemory<byte>))
        {
            value = Unsafe.As<ReadOnlyMemory<byte>, T>(ref data);
            return true;
        }

        if (typeof(T) == typeof(Ignore))
        {
            value = default!;
            return true;
        }

        if (typeof(T) == typeof(int))
        {
            if (data.Length < sizeof(int))
            {
                value = default!;
                return false;
            }

            int decoded = BinaryPrimitives.ReadInt32BigEndian(data.Span);
            value = Unsafe.As<int, T>(ref decoded);
            return true;
        }

        if (typeof(T) == typeof(long))
        {
            if (data.Length < sizeof(long))
            {
                value = default!;
                return false;
            }

            long decoded = BinaryPrimitives.ReadInt64BigEndian(data.Span);
            value = Unsafe.As<long, T>(ref decoded);
            return true;
        }

        if (typeof(T) == typeof(string))
        {
            string decoded = Encoding.UTF8.GetString(data.Span);
            value = Unsafe.As<string, T>(ref decoded);
            return true;
        }

        value = default!;
        return false;
    }
}
