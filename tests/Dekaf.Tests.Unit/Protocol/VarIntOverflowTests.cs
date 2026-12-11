using System.Globalization;
using Dekaf.Networking;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// The last allowed varint byte carries fewer than seven payload bits (four for 32-bit, one for
/// 64-bit). Setting any higher bit there must be rejected rather than truncated to a smaller value.
/// Each case runs on contiguous input and on every two-segment split, so the fast, contiguous-slow
/// and segmented-slow decoders are all covered.
/// </summary>
public class VarIntOverflowTests
{
    public enum VarIntKind
    {
        VarInt,
        UnsignedVarInt,
        VarLong
    }

    [Test]
    [Arguments(VarIntKind.VarInt, new byte[] { 0x80, 0x80, 0x80, 0x80, 0x10 })]
    [Arguments(VarIntKind.VarInt, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x7F })]
    [Arguments(VarIntKind.UnsignedVarInt, new byte[] { 0x80, 0x80, 0x80, 0x80, 0x10 })]
    [Arguments(VarIntKind.UnsignedVarInt, new byte[] { 0x80, 0x80, 0x80, 0x80, 0x40 })]
    [Arguments(VarIntKind.VarLong, new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02 })]
    [Arguments(VarIntKind.VarLong, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F })]
    public async Task OverflowingTerminalByte_ThrowsMalformed(VarIntKind kind, byte[] data)
    {
        foreach (int splitAt in SplitPositions(data))
        {
            await Assert.That(Read(kind, data, splitAt))
                .IsEqualTo("malformed")
                .Because($"split at {splitAt}");
        }
    }

    [Test]
    [Arguments(VarIntKind.VarInt, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x0F }, "-2147483648")]
    [Arguments(VarIntKind.VarInt, new byte[] { 0xFE, 0xFF, 0xFF, 0xFF, 0x0F }, "2147483647")]
    [Arguments(VarIntKind.UnsignedVarInt, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x07 }, "2147483647")]
    [Arguments(VarIntKind.VarLong, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 }, "-9223372036854775808")]
    [Arguments(VarIntKind.VarLong, new byte[] { 0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 }, "9223372036854775807")]
    public async Task MaximumValidEncoding_Decodes(VarIntKind kind, byte[] data, string expected)
    {
        foreach (int splitAt in SplitPositions(data))
        {
            await Assert.That(Read(kind, data, splitAt))
                .IsEqualTo(expected)
                .Because($"split at {splitAt}");
        }
    }

    [Test]
    [Arguments(VarIntKind.VarInt, new byte[] { 0x80, 0x80, 0x80, 0x80 })]
    [Arguments(VarIntKind.UnsignedVarInt, new byte[] { 0x80, 0x80, 0x80, 0x80 })]
    [Arguments(VarIntKind.VarLong, new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80 })]
    public async Task TruncatedBeforeTerminalByte_ThrowsInsufficientData(VarIntKind kind, byte[] data)
    {
        foreach (int splitAt in SplitPositions(data))
        {
            await Assert.That(Read(kind, data, splitAt))
                .IsEqualTo("insufficient")
                .Because($"split at {splitAt}");
        }
    }

    [Test]
    [Arguments(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x08 })]
    [Arguments(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x10 })]
    [Arguments(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x0F })]
    public async Task ConnectionHelper_TerminalByteBeyondInt32_ReturnsFailure(byte[] data)
    {
        (int _, int bytesRead, bool success) = ConnectionHelper.ReadUnsignedVarInt(data);

        await Assert.That(success).IsFalse();
        await Assert.That(bytesRead).IsEqualTo(5);
    }

    // 0 means contiguous input; any other value splits the input into two segments there.
    private static IEnumerable<int> SplitPositions(byte[] data)
    {
        return Enumerable.Range(0, data.Length);
    }

    private static string Read(VarIntKind kind, byte[] data, int splitAt)
    {
        KafkaProtocolReader reader = splitAt == 0
            ? new KafkaProtocolReader(data)
            : new KafkaProtocolReader(SequenceTestHelpers.CreateMultiSegmentSequence(data, splitAt));
        try
        {
            string value = kind switch
            {
                VarIntKind.VarInt => reader.ReadVarInt().ToString(CultureInfo.InvariantCulture),
                VarIntKind.UnsignedVarInt => reader.ReadUnsignedVarInt().ToString(CultureInfo.InvariantCulture),
                _ => reader.ReadVarLong().ToString(CultureInfo.InvariantCulture)
            };
            return reader.Remaining == 0 ? value : $"{value} (remaining {reader.Remaining})";
        }
        catch (MalformedProtocolDataException)
        {
            return "malformed";
        }
        catch (InsufficientDataException)
        {
            return "insufficient";
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(63)]
    [Arguments(-64)]
    [Arguments(64)]
    [Arguments(8191)]
    [Arguments(1_048_575)]
    [Arguments(int.MaxValue)]
    [Arguments(int.MinValue)]
    public async Task SpanVarInt_DecodesLikeTheReader(int value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        writer.WriteVarInt(value);
        writer.WriteVarInt(value);
        byte[] data = buffer.WrittenSpan.ToArray();
        int position = 0;
        int first = KafkaProtocolReader.ReadVarInt(data, ref position);
        int firstEnd = position;
        int second = KafkaProtocolReader.ReadVarInt(data, ref position);
        (int expected, int expectedEnd) = ReadWithReader(data);

        await Assert.That(first).IsEqualTo(expected);
        await Assert.That(second).IsEqualTo(value);
        await Assert.That(firstEnd).IsEqualTo(expectedEnd);
        await Assert.That(position).IsEqualTo(data.Length);
    }

    private static (int Value, int Consumed) ReadWithReader(byte[] data)
    {
        var reader = new KafkaProtocolReader(data);
        int value = reader.ReadVarInt();
        return (value, (int)reader.Consumed);
    }

    [Test]
    [Arguments(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x10 })]
    [Arguments(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80, 0x01 })]
    public async Task SpanVarInt_Overflow_ThrowsMalformed(byte[] data)
    {
        await Assert.That(() =>
        {
            int position = 0;
            _ = KafkaProtocolReader.ReadVarInt(data, ref position);
        }).Throws<MalformedProtocolDataException>();
    }

    [Test]
    [Arguments(new byte[] { })]
    [Arguments(new byte[] { 0x80 })]
    [Arguments(new byte[] { 0x80, 0x80, 0x80 })]
    public async Task SpanVarInt_Truncated_ThrowsInsufficientData(byte[] data)
    {
        await Assert.That(() =>
        {
            int position = 0;
            _ = KafkaProtocolReader.ReadVarInt(data, ref position);
        }).Throws<InsufficientDataException>();
    }
}
