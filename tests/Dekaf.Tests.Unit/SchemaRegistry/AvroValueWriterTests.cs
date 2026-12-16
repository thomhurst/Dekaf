using Avro.IO;
using Dekaf.SchemaRegistry.Avro.Poco;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class AvroValueWriterTests
{
    [Test]
    [Arguments(63L)]
    [Arguments(64L)]
    [Arguments(-64L)]
    [Arguments(-65L)]
    [Arguments(long.MinValue)]
    [Arguments(long.MaxValue)]
    public async Task TryWriteInt64_AtBufferBoundary_RequiresTheFullEncoding(long value)
    {
        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);
        encoder.WriteLong(value);
        encoder.Flush();
        byte[] expected = stream.ToArray();

        byte[] destination = new byte[expected.Length];
        var writer = new AvroValueWriter(destination);
        bool success = writer.TryWriteInt64(value);
        bool complete = writer.IsComplete;
        int written = writer.WrittenCount;

        // Guard both sides of the short slice. A partial prefix inside it is allowed.
        const byte Guard = 0xA5;
        byte[] buffer = new byte[expected.Length + 1];
        buffer[0] = Guard;
        buffer[^1] = Guard;
        var shortWriter = new AvroValueWriter(buffer.AsSpan(1, expected.Length - 1));
        bool shortSuccess = shortWriter.TryWriteInt64(value);
        bool shortComplete = shortWriter.IsComplete;
        bool retrySuccess = shortWriter.TryWriteBoolean(true);
        bool completeAfterRetry = shortWriter.IsComplete;

        await Assert.That(success).IsTrue();
        await Assert.That(complete).IsTrue();
        await Assert.That(written).IsEqualTo(expected.Length);
        await Assert.That(destination.AsSpan().SequenceEqual(expected)).IsTrue();

        await Assert.That(shortSuccess).IsFalse();
        await Assert.That(shortComplete).IsFalse();
        await Assert.That(retrySuccess).IsFalse();
        await Assert.That(completeAfterRetry).IsFalse();
        await Assert.That(buffer[0]).IsEqualTo(Guard);
        await Assert.That(buffer[^1]).IsEqualTo(Guard);
    }

    [Test]
    public async Task TryWriteSingle_AfterPrefix_RequiresTheFullEncoding()
    {
        byte[] expected = [1, 0x00, 0x00, 0xC0, 0xBF];
        byte[] destination = new byte[expected.Length];
        var writer = new AvroValueWriter(destination);
        writer.WriteBoolean(true);
        bool success = writer.TryWriteSingle(-1.5f);
        bool complete = writer.IsComplete;
        int written = writer.WrittenCount;

        byte[] shortBuffer = new byte[expected.Length - 1];
        Array.Fill(shortBuffer, (byte)0xA5);
        var shortWriter = new AvroValueWriter(shortBuffer);
        shortWriter.WriteBoolean(true);
        bool shortSuccess = shortWriter.TryWriteSingle(-1.5f);
        bool shortComplete = shortWriter.IsComplete;

        await Assert.That(success).IsTrue();
        await Assert.That(complete).IsTrue();
        await Assert.That(written).IsEqualTo(expected.Length);
        await Assert.That(destination.AsSpan().SequenceEqual(expected)).IsTrue();
        await Assert.That(shortSuccess).IsFalse();
        await Assert.That(shortComplete).IsFalse();
        await Assert.That(shortBuffer.AsSpan().SequenceEqual<byte>([1, 0xA5, 0xA5, 0xA5])).IsTrue();
    }

    [Test]
    public async Task TryWriteDouble_AfterPrefix_RequiresTheFullEncoding()
    {
        byte[] expected = [1, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xF8, 0xBF];
        byte[] destination = new byte[expected.Length];
        var writer = new AvroValueWriter(destination);
        writer.WriteBoolean(true);
        bool success = writer.TryWriteDouble(-1.5d);
        bool complete = writer.IsComplete;
        int written = writer.WrittenCount;

        byte[] shortBuffer = new byte[expected.Length - 1];
        Array.Fill(shortBuffer, (byte)0xA5);
        var shortWriter = new AvroValueWriter(shortBuffer);
        shortWriter.WriteBoolean(true);
        bool shortSuccess = shortWriter.TryWriteDouble(-1.5d);
        bool shortComplete = shortWriter.IsComplete;

        await Assert.That(success).IsTrue();
        await Assert.That(complete).IsTrue();
        await Assert.That(written).IsEqualTo(expected.Length);
        await Assert.That(destination.AsSpan().SequenceEqual(expected)).IsTrue();
        await Assert.That(shortSuccess).IsFalse();
        await Assert.That(shortComplete).IsFalse();
        await Assert.That(shortBuffer.AsSpan().SequenceEqual<byte>([1, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5, 0xA5])).IsTrue();
    }
}
