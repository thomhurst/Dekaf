using System.Text;
using Avro.IO;
using Dekaf.SchemaRegistry.Avro.Poco;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class AvroValueReaderTests
{
    [Test]
    [Arguments(-2)]
    [Arguments(2)]
    public async Task ReadBlockCount_WithOrWithoutByteSize_LeavesReaderAtFirstItem(int count)
    {
        byte[] payload = count < 0 ? EncodeLongs(count, 2, 7, 8, 0) : EncodeLongs(count, 7, 8, 0);
        var reader = new AvroValueReader(payload);

        int itemCount = reader.ReadBlockCount();
        long first = reader.ReadInt64();
        long second = reader.ReadInt64();
        int terminator = reader.ReadBlockCount();

        await Assert.That(itemCount).IsEqualTo(2);
        await Assert.That(first).IsEqualTo(7L);
        await Assert.That(second).IsEqualTo(8L);
        await Assert.That(terminator).IsZero();
    }

    [Test]
    [Arguments(-2, -1, "byte size cannot be negative")]
    [Arguments(-1_048_577, 0, "exceeds the supported limit")]
    public async Task ReadBlockCount_InvalidHeader_ThrowsInvalidDataException(int count, int byteSize, string reason)
    {
        byte[] payload = EncodeLongs(count, byteSize);

        await Assert.That(() => new AvroValueReader(payload).ReadBlockCount())
            .Throws<InvalidDataException>()
            .WithMessageContaining(reason);
    }

    [Test]
    [Arguments("abcdefghijklmnop", 0)]
    [Arguments("abcdefghijklmnopq", 8)]
    public async Task ReadBytesWithAllocationBudget_ExactBudget_ReturnsBytes(string value, int remainingBytes)
    {
        byte[] bytes = CreateReader(value, remainingBytes).ReadBytesWithAllocationBudget(16);

        await Assert.That(bytes.SequenceEqual(Encoding.ASCII.GetBytes(value))).IsTrue();
    }

    [Test]
    [Arguments("abcdefghijklmnop", 0)]
    [Arguments("abcdefghijklmnopq", 8)]
    public async Task ReadStringBytesWithAllocationBudget_ExactBudget_ReturnsBytes(string value, int remainingBytes)
    {
        byte[] bytes = CreateReader(value, remainingBytes).ReadStringBytesWithAllocationBudget(16);

        await Assert.That(bytes.SequenceEqual(Encoding.ASCII.GetBytes(value))).IsTrue();
    }

    [Test]
    [Arguments("abcdefgh", 0)]
    [Arguments("abcdefghi", 8)]
    public async Task ReadStringWithAllocationBudget_ExactBudget_ReturnsString(string value, int remainingBytes)
    {
        string decoded = CreateReader(value, remainingBytes).ReadStringWithAllocationBudget(16);

        await Assert.That(decoded).IsEqualTo(value);
    }

    [Test]
    public async Task ReadBytesWithAllocationBudget_OneByteShort_ThrowsInvalidDataException()
    {
        await Assert.That(() => CreateReader("abcdefghijklmnopq", 7).ReadBytesWithAllocationBudget(16))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task ReadStringBytesWithAllocationBudget_OneByteShort_ThrowsInvalidDataException()
    {
        await Assert.That(() => CreateReader("abcdefghijklmnopq", 7).ReadStringBytesWithAllocationBudget(16))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task ReadStringWithAllocationBudget_OneByteShort_ThrowsInvalidDataException()
    {
        await Assert.That(() => CreateReader("abcdefghi", 7).ReadStringWithAllocationBudget(16))
            .Throws<InvalidDataException>();
    }

    private static AvroValueReader CreateReader(string value, int remainingBytes)
    {
        // Avro strings and bytes share the same length-prefixed encoding for these ASCII payloads.
        byte[] payload = new byte[value.Length + 1];
        var writer = new AvroValueWriter(payload);
        writer.WriteString(value);

        var reader = new AvroValueReader(payload.AsSpan(0, writer.WrittenCount));
        int consumed = 8 * 1024 * 1024 - remainingBytes;
        reader.ValidateCollectionAllocation<byte>(consumed, consumed, decodedItemAllocationSize: 0);
        return reader;
    }

    private static byte[] EncodeLongs(params long[] values)
    {
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        foreach (long value in values)
        {
            encoder.WriteLong(value);
        }

        encoder.Flush();
        return stream.ToArray();
    }
}
