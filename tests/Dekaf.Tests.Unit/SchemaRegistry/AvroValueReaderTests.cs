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
