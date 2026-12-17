using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Dekaf.Serialization;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Serialization;

public class SerializerTests
{
    private static SerializationContext CreateContext(string topic = "test")
    {
        return new()
        {
            Topic = topic,
            Component = SerializationComponent.Value
        };
    }

    [Test]
    public async Task StringSerializer_SerializesAndDeserializes()
    {
        ISerde<string> serializer = Serializers.String;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize("hello world", ref buffer, context);
        string result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo("hello world");
    }

    [Test]
    [Arguments("")]
    [Arguments("hello world")]
    [Arguments("caf\u00e9 \u2603 \ud83d\ude80")]
    public async Task StringSerializer_Serialize_PreservesUtf8Bytes(string value)
    {
        ISerde<string> serializer = Serializers.String;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        byte[] expected = Encoding.UTF8.GetBytes(value);

        serializer.Serialize(value, ref buffer, context);

        await Assert.That(buffer.WrittenMemory.ToArray().SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task StringSerializer_Serialize_Ascii_ReservesOneBytePerChar()
    {
        ISerde<string> serializer = Serializers.String;
        SerializationContext context = CreateContext();
        string value = "ascii-only";
        var buffer = new TrackingBufferWriter(64, exactSpans: true);

        serializer.Serialize(value, ref buffer, context);

        await Assert.That(buffer.GetSpanCallCount).IsEqualTo(1);
        await Assert.That(buffer.LastSizeHint).IsEqualTo(value.Length);
        await Assert.That(buffer.WrittenMemory.ToArray().SequenceEqual(Encoding.UTF8.GetBytes(value))).IsTrue();
    }

    [Test]
    public async Task StringSerializer_Serialize_MultiByte_ReservesExactByteCountWhenFirstSpanIsTooSmall()
    {
        ISerde<string> serializer = Serializers.String;
        SerializationContext context = CreateContext();
        string value = "A\u0800\ud83d\ude80";
        byte[] expected = Encoding.UTF8.GetBytes(value);
        var buffer = new TrackingBufferWriter(64, exactSpans: true);

        serializer.Serialize(value, ref buffer, context);

        await Assert.That(buffer.GetSpanCallCount).IsEqualTo(2);
        await Assert.That(buffer.LastSizeHint).IsEqualTo(expected.Length);
        await Assert.That(buffer.WrittenCount).IsEqualTo(expected.Length);
        await Assert.That(buffer.WrittenMemory.ToArray().SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task StringSerializer_Serialize_LargerSpan_EncodesMultiByteInOneReservation()
    {
        ISerde<string> serializer = Serializers.String;
        SerializationContext context = CreateContext();
        string value = "A\u0800\ud83d\ude80";
        byte[] expected = Encoding.UTF8.GetBytes(value);
        var buffer = new TrackingBufferWriter(64);

        serializer.Serialize(value, ref buffer, context);

        await Assert.That(buffer.GetSpanCallCount).IsEqualTo(1);
        await Assert.That(buffer.WrittenMemory.ToArray().SequenceEqual(expected)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StringSerializers_Serialize_Empty_WritesNothingWithoutReserving(bool nullable)
    {
        SerializationContext context = CreateContext();
        var buffer = new TrackingBufferWriter(8, exactSpans: true);

        if (nullable)
        {
            Serializers.NullableString.Serialize(string.Empty, ref buffer, context);
        }
        else
        {
            Serializers.String.Serialize(string.Empty, ref buffer, context);
        }

        await Assert.That(buffer.GetSpanCallCount).IsEqualTo(0);
        await Assert.That(buffer.WrittenCount).IsEqualTo(0);
    }

    [Test]
    [MethodDataSource(nameof(Utf8BoundaryStrings))]
    public async Task StringSerializers_Serialize_ExactSpans_MatchUtf8Encoding(string value)
    {
        SerializationContext context = CreateContext();
        byte[] expected = Encoding.UTF8.GetBytes(value);
        var buffer = new TrackingBufferWriter(1024, exactSpans: true);
        var nullableBuffer = new TrackingBufferWriter(1024, exactSpans: true);

        Serializers.String.Serialize(value, ref buffer, context);
        Serializers.NullableString.Serialize(value, ref nullableBuffer, context);

        await Assert.That(buffer.WrittenMemory.ToArray().SequenceEqual(expected)).IsTrue();
        await Assert.That(nullableBuffer.WrittenMemory.ToArray().SequenceEqual(expected)).IsTrue();
    }

    public static IEnumerable<string> Utf8BoundaryStrings()
    {
        yield return "a";
        yield return new string('a', 127);
        yield return new string('a', 128);
        yield return new string('\u00e9', 1);
        yield return new string('\u00e9', 64);
        yield return "ascii-prefix-\u0800";
        yield return string.Concat(Enumerable.Repeat("\ud83d\ude80", 40));
    }

    [Test]
    public async Task Int32Serializer_SerializesAndDeserializes()
    {
        ISerde<int> serializer = Serializers.Int32;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(42, ref buffer, context);
        int result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(42);
    }

    [Test]
    public async Task Int64Serializer_SerializesAndDeserializes()
    {
        ISerde<long> serializer = Serializers.Int64;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(9876543210L, ref buffer, context);
        long result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(9876543210L);
    }

    [Test]
    public async Task GuidSerializer_ReadsAndWritesBigEndianBytes()
    {
        var value = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        byte[] expected = [0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF];

        await AssertWireFormat(Serializers.Guid, value, expected);
    }

    [Test]
    public async Task DoubleSerializer_ReadsAndWritesBigEndianBytes()
    {
        await AssertWireFormat(Serializers.Double, -1.5, [0xBF, 0xF8, 0, 0, 0, 0, 0, 0]);
    }

    [Test]
    public async Task DoubleSerializer_PreservesNegativeZeroSignBit()
    {
        double result = await AssertWireFormat(Serializers.Double, -0.0, [0x80, 0, 0, 0, 0, 0, 0, 0]);

        await Assert.That(double.IsNegative(result)).IsTrue();
    }

    [Test]
    public async Task FloatSerializer_ReadsAndWritesBigEndianBytes()
    {
        await AssertWireFormat(Serializers.Float, -1.5f, [0xBF, 0xC0, 0, 0]);
    }

    [Test]
    public async Task FloatSerializer_PreservesNegativeZeroSignBit()
    {
        float result = await AssertWireFormat(Serializers.Float, -0.0f, [0x80, 0, 0, 0]);

        await Assert.That(float.IsNegative(result)).IsTrue();
    }

    private static async Task<T> AssertWireFormat<T>(ISerde<T> serializer, T value, byte[] expected)
    {
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(value, ref buffer, context);
        T result = serializer.Deserialize(expected, context);

        await Assert.That(buffer.WrittenSpan.SequenceEqual(expected)).IsTrue();
        await Assert.That(result).IsEqualTo(value);

        return result;
    }

    [Test]
    public async Task GuidSerializer_SerializesAndDeserializes()
    {
        ISerde<Guid> serializer = Serializers.Guid;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var guid = Guid.NewGuid();

        serializer.Serialize(guid, ref buffer, context);
        Guid result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(guid);
    }

    [Test]
    public async Task ByteArraySerializer_SerializesAndDeserializes()
    {
        ISerde<byte[]> serializer = Serializers.ByteArray;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        byte[] data = new byte[] { 1, 2, 3, 4, 5 };

        serializer.Serialize(data, ref buffer, context);
        byte[] result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEquivalentTo(data, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ByteArraySerializer_DeserializeFullArray_ReturnsIndependentCopy()
    {
        byte[] input = [1, 2, 3];

        byte[] result = Serializers.ByteArray.Deserialize(input, CreateContext());

        input[0] = 4;
        await Assert.That(result).IsEquivalentTo(new byte[] { 1, 2, 3 }, CollectionOrdering.Matching);

        result[1] = 5;
        await Assert.That(input[1]).IsEqualTo((byte)2);
    }

    [Test]
    public async Task ByteArraySerializer_NullRecord_ReturnsNull()
    {
        ISerde<byte[]> serializer = Serializers.ByteArray;
        var context = new SerializationContext
        {
            Topic = "test",
            Component = SerializationComponent.Value,
            IsNull = true
        };

        byte[] result = serializer.Deserialize(ReadOnlyMemory<byte>.Empty, context);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task DoubleSerializer_SerializesAndDeserializes()
    {
        ISerde<double> serializer = Serializers.Double;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(3.14159, ref buffer, context);
        double result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(3.14159);
    }

    #region Float Serializer Tests

    [Test]
    public async Task FloatSerializer_RoundTrip_Zero()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(0f, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(0f);
    }

    [Test]
    public async Task FloatSerializer_RoundTrip_PositiveValue()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(1.5f, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(1.5f);
    }

    [Test]
    public async Task FloatSerializer_RoundTrip_NegativeValue()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(-1.5f, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(-1.5f);
    }

    [Test]
    public async Task FloatSerializer_RoundTrip_MinValue()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(float.MinValue, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(float.MinValue);
    }

    [Test]
    public async Task FloatSerializer_RoundTrip_MaxValue()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(float.MaxValue, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(float.MaxValue);
    }

    [Test]
    public async Task FloatSerializer_RoundTrip_NaN()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(float.NaN, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(float.IsNaN(result)).IsTrue();
    }

    [Test]
    public async Task FloatSerializer_RoundTrip_PositiveInfinity()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(float.PositiveInfinity, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(float.PositiveInfinity);
    }

    [Test]
    public async Task FloatSerializer_RoundTrip_NegativeInfinity()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(float.NegativeInfinity, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(float.NegativeInfinity);
    }

    [Test]
    public async Task FloatSerializer_RoundTrip_NegativeZero()
    {
        ISerde<float> serializer = Serializers.Float;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        float value = -0f;

        serializer.Serialize(value, ref buffer, context);
        float result = serializer.Deserialize(buffer.WrittenMemory, context);

        // -0f == 0f per IEEE 754 equality, but the sign bit must be preserved
        await Assert.That(float.IsNegative(result)).IsTrue();
        await Assert.That(BitConverter.SingleToInt32Bits(result)).IsEqualTo(BitConverter.SingleToInt32Bits(value));
    }

    #endregion

    #region DateTime Serializer Tests

    [Test]
    public async Task DateTimeSerializer_ReadsAndWritesBigEndianUtcTicks()
    {
        ISerde<DateTime> serializer = Serializers.DateTime;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var value = new DateTime(0x0812_3456_789A_BCDE, DateTimeKind.Utc);
        byte[] expected = [0x08, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE];

        serializer.Serialize(value, ref buffer, context);
        DateTime result = serializer.Deserialize(expected, context);

        await Assert.That(buffer.WrittenSpan.SequenceEqual(expected)).IsTrue();
        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task DateTimeSerializer_RoundTrip_MinValue()
    {
        ISerde<DateTime> serializer = Serializers.DateTime;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        DateTime value = DateTime.MinValue.ToUniversalTime();

        serializer.Serialize(value, ref buffer, context);
        DateTime result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task DateTimeSerializer_RoundTrip_MaxValue()
    {
        ISerde<DateTime> serializer = Serializers.DateTime;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        DateTime value = DateTime.MaxValue.ToUniversalTime();

        serializer.Serialize(value, ref buffer, context);
        DateTime result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task DateTimeSerializer_RoundTrip_UtcNow()
    {
        ISerde<DateTime> serializer = Serializers.DateTime;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        DateTime value = DateTime.UtcNow;

        serializer.Serialize(value, ref buffer, context);
        DateTime result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task DateTimeSerializer_RoundTrip_SpecificDate()
    {
        ISerde<DateTime> serializer = Serializers.DateTime;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var value = new DateTime(2024, 6, 15, 14, 30, 45, DateTimeKind.Utc);

        serializer.Serialize(value, ref buffer, context);
        DateTime result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task DateTimeSerializer_RoundTrip_LocalKind_NormalizesToUtc()
    {
        ISerde<DateTime> serializer = Serializers.DateTime;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var localDateTime = new DateTime(2024, 6, 15, 14, 30, 45, DateTimeKind.Local);

        serializer.Serialize(localDateTime, ref buffer, context);
        DateTime result = serializer.Deserialize(buffer.WrittenMemory, context);

        // Result must always be UTC regardless of input kind
        await Assert.That(result.Kind).IsEqualTo(DateTimeKind.Utc);
        // The UTC ticks must match what ToUniversalTime() produces
        await Assert.That(result.Ticks).IsEqualTo(localDateTime.ToUniversalTime().Ticks);
    }

    [Test]
    public async Task DateTimeSerializer_RoundTrip_UnspecifiedKind_NormalizesToUtc()
    {
        ISerde<DateTime> serializer = Serializers.DateTime;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var unspecifiedDateTime = new DateTime(2024, 6, 15, 14, 30, 45, DateTimeKind.Unspecified);

        serializer.Serialize(unspecifiedDateTime, ref buffer, context);
        DateTime result = serializer.Deserialize(buffer.WrittenMemory, context);

        // Result must always be UTC regardless of input kind
        await Assert.That(result.Kind).IsEqualTo(DateTimeKind.Utc);
        // Unspecified is treated as local by ToUniversalTime()
        await Assert.That(result.Ticks).IsEqualTo(unspecifiedDateTime.ToUniversalTime().Ticks);
    }

    #endregion

    #region DateTimeOffset Serializer Tests

    [Test]
    [Arguments(330, "08123456789ABCDE014A")]
    [Arguments(-300, "08123456789ABCDEFED4")]
    public async Task DateTimeOffsetSerializer_ReadsAndWritesBigEndianUtcTicksAndOffsetMinutes(int offsetMinutes, string hex)
    {
        ISerde<DateTimeOffset> serializer = Serializers.DateTimeOffset;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var utc = new DateTimeOffset(0x0812_3456_789A_BCDE, TimeSpan.Zero);
        var offset = TimeSpan.FromMinutes(offsetMinutes);
        byte[] expected = Convert.FromHexString(hex);

        serializer.Serialize(utc.ToOffset(offset), ref buffer, context);
        DateTimeOffset result = serializer.Deserialize(expected, context);

        await Assert.That(buffer.WrittenSpan.SequenceEqual(expected)).IsTrue();
        await Assert.That(result.UtcTicks).IsEqualTo(utc.UtcTicks);
        await Assert.That(result.Offset).IsEqualTo(offset);
    }

    [Test]
    public async Task DateTimeOffsetSerializer_RoundTrip_UtcOffset()
    {
        ISerde<DateTimeOffset> serializer = Serializers.DateTimeOffset;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var value = new DateTimeOffset(2024, 6, 15, 14, 30, 45, TimeSpan.Zero);

        serializer.Serialize(value, ref buffer, context);
        DateTimeOffset result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Offset).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task DateTimeOffsetSerializer_RoundTrip_PositiveOffset()
    {
        ISerde<DateTimeOffset> serializer = Serializers.DateTimeOffset;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var offset = new TimeSpan(5, 30, 0);
        var value = new DateTimeOffset(2024, 6, 15, 14, 30, 45, offset);

        serializer.Serialize(value, ref buffer, context);
        DateTimeOffset result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Offset).IsEqualTo(offset);
    }

    [Test]
    public async Task DateTimeOffsetSerializer_RoundTrip_NegativeOffset()
    {
        ISerde<DateTimeOffset> serializer = Serializers.DateTimeOffset;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var offset = new TimeSpan(-8, 0, 0);
        var value = new DateTimeOffset(2024, 6, 15, 14, 30, 45, offset);

        serializer.Serialize(value, ref buffer, context);
        DateTimeOffset result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Offset).IsEqualTo(offset);
    }

    [Test]
    public async Task DateTimeOffsetSerializer_RoundTrip_MinValue()
    {
        ISerde<DateTimeOffset> serializer = Serializers.DateTimeOffset;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        DateTimeOffset value = DateTimeOffset.MinValue;

        serializer.Serialize(value, ref buffer, context);
        DateTimeOffset result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Offset).IsEqualTo(value.Offset);
    }

    [Test]
    public async Task DateTimeOffsetSerializer_RoundTrip_MaxValue()
    {
        ISerde<DateTimeOffset> serializer = Serializers.DateTimeOffset;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        DateTimeOffset value = DateTimeOffset.MaxValue;

        serializer.Serialize(value, ref buffer, context);
        DateTimeOffset result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
        await Assert.That(result.Offset).IsEqualTo(value.Offset);
    }

    #endregion

    #region TimeSpan Serializer Tests

    [Test]
    public async Task TimeSpanSerializer_ReadsAndWritesNegativeBigEndianTicks()
    {
        ISerde<TimeSpan> serializer = Serializers.TimeSpan;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var value = TimeSpan.FromTicks(-0x0123_4567_89AB_CDEF);
        byte[] expected = [0xFE, 0xDC, 0xBA, 0x98, 0x76, 0x54, 0x32, 0x11];

        serializer.Serialize(value, ref buffer, context);
        TimeSpan result = serializer.Deserialize(expected, context);

        await Assert.That(buffer.WrittenSpan.SequenceEqual(expected)).IsTrue();
        await Assert.That(result).IsEqualTo(value);
    }

    [Test]
    public async Task TimeSpanSerializer_RoundTrip_Zero()
    {
        ISerde<TimeSpan> serializer = Serializers.TimeSpan;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(TimeSpan.Zero, ref buffer, context);
        TimeSpan result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task TimeSpanSerializer_RoundTrip_OneHour()
    {
        ISerde<TimeSpan> serializer = Serializers.TimeSpan;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var value = TimeSpan.FromHours(1);

        serializer.Serialize(value, ref buffer, context);
        TimeSpan result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
    }

    [Test]
    public async Task TimeSpanSerializer_RoundTrip_MinValue()
    {
        ISerde<TimeSpan> serializer = Serializers.TimeSpan;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(TimeSpan.MinValue, ref buffer, context);
        TimeSpan result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(TimeSpan.MinValue);
    }

    [Test]
    public async Task TimeSpanSerializer_RoundTrip_MaxValue()
    {
        ISerde<TimeSpan> serializer = Serializers.TimeSpan;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(TimeSpan.MaxValue, ref buffer, context);
        TimeSpan result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(TimeSpan.MaxValue);
    }

    [Test]
    public async Task TimeSpanSerializer_RoundTrip_NegativeValue()
    {
        ISerde<TimeSpan> serializer = Serializers.TimeSpan;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        var value = TimeSpan.FromMinutes(-90);

        serializer.Serialize(value, ref buffer, context);
        TimeSpan result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo(value);
    }

    #endregion

    #region NullableString Serializer Tests

    [Test]
    public async Task NullableStringSerializer_NonNull_SerializesAndDeserializes()
    {
        ISerde<string?> serializer = Serializers.NullableString;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize("test value", ref buffer, context);

        string? result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result).IsEqualTo("test value");
    }

    [Test]
    public async Task NullableStringSerializer_EmptyPayload_DistinguishesEmptyStringFromTombstone()
    {
        ISerde<string?> serializer = Serializers.NullableString;
        SerializationContext context = CreateContext();
        ReadOnlyMemory<byte> payload = ReadOnlyMemory<byte>.Empty;

        context.IsNull = false;
        string? empty = serializer.Deserialize(payload, context);

        context.IsNull = true;
        string? tombstone = serializer.Deserialize(payload, context);

        await Assert.That(empty).IsEqualTo(string.Empty);
        await Assert.That(tombstone).IsNull();
    }

    [Test]
    public async Task NullableStringSerializer_Null_WritesNoBytes()
    {
        ISerde<string?> serializer = Serializers.NullableString;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(null, ref buffer, context);

        await Assert.That(buffer.WrittenCount).IsEqualTo(0);
    }

    #endregion

    #region RawBytes Serializer Tests

    [Test]
    public async Task RawBytesSerializer_SingleSegment_SerializesAndDeserializes()
    {
        ISerde<ReadOnlyMemory<byte>> serializer = Serializers.RawBytes;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        byte[] data = new byte[] { 1, 2, 3, 4, 5 };

        serializer.Serialize(data, ref buffer, context);
        ReadOnlyMemory<byte> result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result.ToArray()).IsEquivalentTo(data, CollectionOrdering.Matching);
    }

    [Test]
    public async Task RawBytesSerializer_Deserialize_IsZeroCopy_SameUnderlyingArray()
    {
        ISerde<ReadOnlyMemory<byte>> serializer = Serializers.RawBytes;
        SerializationContext context = CreateContext();
        byte[] originalData = new byte[] { 10, 20, 30, 40, 50 };

        ReadOnlyMemory<byte> result = serializer.Deserialize((ReadOnlyMemory<byte>)originalData, context);

        // Verify value equality
        await Assert.That(result.ToArray()).IsEquivalentTo(originalData, CollectionOrdering.Matching);

        // Verify zero-copy: the returned memory must share the same underlying array
        bool gotSegment = MemoryMarshal.TryGetArray(result, out ArraySegment<byte> segment);
        await Assert.That(gotSegment).IsTrue();
        await Assert.That(ReferenceEquals(segment.Array, originalData)).IsTrue();
    }

    [Test]
    public async Task RawBytesSerializer_EmptyData_ReturnsEmptyMemory()
    {
        ISerde<ReadOnlyMemory<byte>> serializer = Serializers.RawBytes;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        serializer.Serialize(ReadOnlyMemory<byte>.Empty, ref buffer, context);
        ReadOnlyMemory<byte> result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result.Length).IsEqualTo(0);
        await Assert.That(result.IsEmpty).IsTrue();
    }

    [Test]
    public async Task RawBytesSerializer_LargePayload_1KB_SerializesAndDeserializes()
    {
        ISerde<ReadOnlyMemory<byte>> serializer = Serializers.RawBytes;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        byte[] data = new byte[1024];
        Random.Shared.NextBytes(data);

        serializer.Serialize(data, ref buffer, context);
        ReadOnlyMemory<byte> result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result.Length).IsEqualTo(1024);
        await Assert.That(result.ToArray().SequenceEqual(data)).IsTrue();
    }

    [Test]
    public async Task RawBytesSerializer_LargePayload_1MB_SerializesAndDeserializes()
    {
        ISerde<ReadOnlyMemory<byte>> serializer = Serializers.RawBytes;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();
        byte[] data = new byte[1024 * 1024]; // 1MB
        Random.Shared.NextBytes(data);

        serializer.Serialize(data, ref buffer, context);
        ReadOnlyMemory<byte> result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result.Length).IsEqualTo(1024 * 1024);
        await Assert.That(result.ToArray().SequenceEqual(data)).IsTrue();
    }

    [Test]
    public async Task RawBytesSerializer_SerializeFromMemory_PreservesData()
    {
        ISerde<ReadOnlyMemory<byte>> serializer = Serializers.RawBytes;
        var buffer = new ArrayBufferWriter<byte>();
        SerializationContext context = CreateContext();

        // Serialize from a ReadOnlyMemory slice (not starting at 0)
        byte[] fullArray = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        var slice = new ReadOnlyMemory<byte>(fullArray, 3, 4); // [3, 4, 5, 6]

        serializer.Serialize(slice, ref buffer, context);
        ReadOnlyMemory<byte> result = serializer.Deserialize(buffer.WrittenMemory, context);

        await Assert.That(result.ToArray()).IsEquivalentTo(new byte[] { 3, 4, 5, 6 }, CollectionOrdering.Matching);
    }

    #endregion

    private sealed class TrackingBufferWriter(int capacity, bool exactSpans = false) : IBufferWriter<byte>
    {
        private readonly byte[] _buffer = new byte[capacity];

        public int GetSpanCallCount
        {
            get; private set;
        }

        public int LastSizeHint
        {
            get; private set;
        }

        public int WrittenCount
        {
            get; private set;
        }

        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, WrittenCount);

        public void Advance(int count)
        {
            WrittenCount += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            LastSizeHint = sizeHint;
            return _buffer.AsMemory(WrittenCount);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            GetSpanCallCount++;
            LastSizeHint = sizeHint;
            return exactSpans
                ? _buffer.AsSpan(WrittenCount, sizeHint)
                : _buffer.AsSpan(WrittenCount);
        }
    }
}
