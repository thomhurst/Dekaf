using System.Text;
using Dekaf.Serialization;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Serialization;

public sealed class BuiltInDeserializerFastPathTests
{
    [Test]
    public async Task IsBuiltIn_RecognizesOnlyTheSharedContextFreeInstances()
    {
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn(Serializers.RawBytes)).IsTrue();
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn(Serializers.Ignore)).IsTrue();
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn(Serializers.String)).IsTrue();
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn(Serializers.Int32)).IsTrue();
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn(Serializers.Int64)).IsTrue();

        // NullableString reads SerializationContext.IsNull, so it keeps the deserializer call.
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn(Serializers.NullableString)).IsFalse();
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn(Serializers.ByteArray)).IsFalse();
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn(new StringSerde())).IsFalse();
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn<string>(null)).IsFalse();
        // A covariant view of the string instance must not reinterpret a string as another type.
        await Assert.That(BuiltInDeserializerFastPath.IsBuiltIn<object>(Serializers.String)).IsFalse();
    }

    [Test]
    [Arguments(new byte[0])]
    [Arguments(new byte[] { 0x68, 0x69 })]
    [Arguments(new byte[] { 0xFF, 0xFE, 0x41 })]
    public async Task TryDeserialize_MatchesBuiltInDeserializers(byte[] payload)
    {
        var data = new ReadOnlyMemory<byte>(payload);
        var context = new SerializationContext { Topic = "t", Component = SerializationComponent.Value };

        await Assert.That(BuiltInDeserializerFastPath.TryDeserialize(data, out string text)).IsTrue();
        await Assert.That(text).IsEqualTo(Serializers.String.Deserialize(data, context));

        await Assert.That(BuiltInDeserializerFastPath.TryDeserialize(data, out ReadOnlyMemory<byte> raw)).IsTrue();
        await Assert.That(raw.Equals(Serializers.RawBytes.Deserialize(data, context))).IsTrue();

        await Assert.That(BuiltInDeserializerFastPath.TryDeserialize(data, out Ignore _)).IsTrue();
    }

    [Test]
    public async Task TryDeserialize_RawBytes_PreservesOriginalMemorySlice()
    {
        byte[] buffer = [0xAA, 1, 2, 3, 0xBB];
        ReadOnlyMemory<byte> input = buffer.AsMemory(1, 3);
        byte[] expected = [1, 2, 3];
        var context = new SerializationContext { Topic = "t", Component = SerializationComponent.Value };

        ReadOnlyMemory<byte> direct = Serializers.RawBytes.Deserialize(input, context);
        await Assert.That(direct.Equals(input)).IsTrue();
        await Assert.That(direct.ToArray()).IsEquivalentTo(expected, CollectionOrdering.Matching);

        await Assert.That(BuiltInDeserializerFastPath.TryDeserialize(input, out ReadOnlyMemory<byte> fast)).IsTrue();
        await Assert.That(fast.Equals(input)).IsTrue();
        await Assert.That(fast.ToArray()).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task TryDeserialize_Integers_MatchBuiltInDeserializersAndRejectShortInput()
    {
        byte[] payload = [0x80, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06];
        var context = new SerializationContext { Topic = "t", Component = SerializationComponent.Value };

        await Assert.That(BuiltInDeserializerFastPath.TryDeserialize(payload, out int int32)).IsTrue();
        await Assert.That(int32).IsEqualTo(Serializers.Int32.Deserialize(payload, context));
        await Assert.That(BuiltInDeserializerFastPath.TryDeserialize(payload, out long int64)).IsTrue();
        await Assert.That(int64).IsEqualTo(Serializers.Int64.Deserialize(payload, context));

        // The built-in deserializers throw for these; the fast path declines so they still run.
        await Assert.That(BuiltInDeserializerFastPath.TryDeserialize(payload.AsMemory(0, 3), out int _)).IsFalse();
        await Assert.That(BuiltInDeserializerFastPath.TryDeserialize(payload.AsMemory(0, 7), out long _)).IsFalse();
    }

    [Test]
    public async Task TryDeserializeKey_NullKeyIsDefaultWithoutDecoding()
    {
        await Assert.That(BuiltInDeserializerFastPath.TryDeserializeKey(ReadOnlyMemory<byte>.Empty, isNull: true, out int key))
            .IsTrue();
        await Assert.That(key).IsEqualTo(0);
        await Assert.That(BuiltInDeserializerFastPath.TryDeserializeKey(
                Encoding.UTF8.GetBytes("k"), isNull: true, out string? text))
            .IsTrue();
        await Assert.That(text).IsNull();
    }
}
