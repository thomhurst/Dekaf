using System.Buffers;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit;

internal static class PreparedSerializerTestExtensions
{
    public static bool TrySerializePreparedForTest<T>(
        this ISerializer<T> serializer,
        T value,
        ArrayBufferWriter<byte> destination,
        SerializationContext context)
    {
        return ((IPreparedSerializer<T>)serializer).TrySerializePrepared(value, ref destination, context);
    }
}
