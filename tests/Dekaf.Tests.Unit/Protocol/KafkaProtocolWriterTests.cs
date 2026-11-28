using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Protocol;

public class KafkaProtocolWriterTests
{
    [Test]
    public async Task WriteInt16_WritesBigEndian()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt16(0x0102);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x01, 0x02 });
    }

    [Test]
    public async Task WriteInt32_WritesBigEndian()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(0x01020304);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x01, 0x02, 0x03, 0x04 });
    }

    [Test]
    public async Task WriteInt64_WritesBigEndian()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt64(0x0102030405060708);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 });
    }

    [Test]
    public async Task WriteVarInt_WritesZero()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteVarInt(0);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x00 });
    }

    [Test]
    public async Task WriteVarInt_WritesPositiveNumber()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteVarInt(1);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x02 }); // ZigZag encoded
    }

    [Test]
    public async Task WriteVarInt_WritesNegativeNumber()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteVarInt(-1);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x01 }); // ZigZag encoded
    }

    [Test]
    public async Task WriteString_WritesNullString()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteString(null);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0xFF, 0xFF }); // -1 as int16
    }

    [Test]
    public async Task WriteString_WritesEmptyString()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteString(string.Empty);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x00, 0x00 }); // 0 length
    }

    [Test]
    public async Task WriteString_WritesUtf8String()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteString("test");

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x00, 0x04, (byte)'t', (byte)'e', (byte)'s', (byte)'t' });
    }

    [Test]
    public async Task WriteCompactString_WritesUtf8String()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteCompactString("test");

        byte[] result = buffer.WrittenSpan.ToArray();
        // Length + 1 = 5, encoded as varint
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x05, (byte)'t', (byte)'e', (byte)'s', (byte)'t' });
    }

    [Test]
    public async Task StackallocStringWriters_SkipLocalsInit()
    {
        MethodInfo?[] methods = new[]
        {
            typeof(KafkaProtocolWriter).GetMethod(
                nameof(KafkaProtocolWriter.WriteString),
                BindingFlags.Instance | BindingFlags.Public,
                [typeof(string)]),
            typeof(KafkaProtocolWriter).GetMethod(
                nameof(KafkaProtocolWriter.WriteStringContent),
                BindingFlags.Instance | BindingFlags.Public,
                [typeof(string)]),
            typeof(KafkaProtocolWriter).GetMethod(
                nameof(KafkaProtocolWriter.WriteCompactString),
                BindingFlags.Instance | BindingFlags.Public,
                [typeof(string)]),
            typeof(KafkaProtocolWriter).GetMethod(
                nameof(KafkaProtocolWriter.WriteString),
                BindingFlags.Instance | BindingFlags.Public,
                [typeof(ReadOnlySpan<char>)]),
            typeof(KafkaProtocolWriter).GetMethod(
                nameof(KafkaProtocolWriter.WriteCompactString),
                BindingFlags.Instance | BindingFlags.Public,
                [typeof(ReadOnlySpan<char>)])
        };

        foreach (MethodInfo? method in methods)
        {
            await Assert.That(method).IsNotNull();
            bool hasSkipLocalsInitAttribute = method!.GetCustomAttributes(inherit: false)
                .Any(attribute => attribute.GetType().FullName == typeof(SkipLocalsInitAttribute).FullName);

            await Assert.That(hasSkipLocalsInitAttribute).IsTrue();
        }
    }

    [Test]
    public async Task WriteBoolean_WritesTrue()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteBoolean(true);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x01 });
    }

    [Test]
    public async Task WriteBoolean_WritesFalse()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteBoolean(false);

        byte[] result = buffer.WrittenSpan.ToArray();
        await Assert.That(result).IsEquivalentTo(new byte[] { 0x00 });
    }

    [Test]
    public async Task BytesWritten_TracksWrittenBytes()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(42);
        writer.WriteInt16(1);

        await Assert.That(writer.BytesWritten).IsEqualTo(6);
    }
}
