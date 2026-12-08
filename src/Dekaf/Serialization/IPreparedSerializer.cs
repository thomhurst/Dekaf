using System.Buffers;

namespace Dekaf.Serialization;

/// <summary>
/// Internal contract for a serializer that can check for prepared state and serialize with it in one call, so
/// that a synchronous caller pays for preparation only while the serializer is not prepared.
/// </summary>
internal interface IPreparedSerializer<in T>
{
    /// <summary>
    /// Serializes the value when everything it needs is prepared. Otherwise returns false and writes nothing;
    /// the caller then prepares the serializer.
    /// </summary>
    bool TrySerializePrepared<TWriter>(T value, ref TWriter destination, SerializationContext context)
        where TWriter : IBufferWriter<byte>
#if NET9_0_OR_GREATER
        , allows ref struct
#endif
    ;
}
