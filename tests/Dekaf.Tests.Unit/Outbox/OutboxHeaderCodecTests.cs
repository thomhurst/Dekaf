using Dekaf.Outbox;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Outbox;

public class OutboxHeaderCodecTests
{
    [Test]
    public async Task Encode_NullHeaders_ReturnsNull()
    {
        await Assert.That(OutboxHeaderCodec.Encode(null)).IsNull();
    }

    [Test]
    public async Task Encode_EmptyHeaders_ReturnsNull()
    {
        await Assert.That(OutboxHeaderCodec.Encode(new Headers())).IsNull();
    }

    [Test]
    public async Task Decode_NullBlob_ReturnsNull()
    {
        await Assert.That(OutboxHeaderCodec.Decode(null)).IsNull();
    }

    [Test]
    public async Task Encode_StampsFormatVersion()
    {
        byte[] blob = OutboxHeaderCodec.Encode(new Headers().Add("a", "b"))!;

        await Assert.That(blob[0]).IsEqualTo((byte)1);
    }

    [Test]
    public async Task Decode_UnknownVersion_Throws()
    {
        byte[] blob = OutboxHeaderCodec.Encode(new Headers().Add("a", "b"))!;
        blob[0] = 99;

        await Assert.That(() => OutboxHeaderCodec.Decode(blob)).Throws<FormatException>();
    }

    [Test]
    public async Task Decode_CountExceedingRemainingBytes_ThrowsInsteadOfAllocating()
    {
        // A corrupt 5-byte blob claiming int.MaxValue headers must be rejected as
        // malformed, not turned into an enormous allocation.
        byte[] blob = new byte[5];
        blob[0] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(1), int.MaxValue);

        await Assert.That(() => OutboxHeaderCodec.Decode(blob)).Throws<FormatException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(4)]
    public async Task Decode_BlobShorterThanPreamble_ThrowsFormatException(int length)
    {
        byte[] blob = new byte[length];
        if (length > 0)
        {
            blob[0] = 1;
        }

        await Assert.That(() => OutboxHeaderCodec.Decode(blob)).Throws<FormatException>();
    }

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(7)]
    [Arguments(8)]
    [Arguments(10)]
    [Arguments(11)]
    [Arguments(14)]
    public async Task Decode_TruncatedHeader_ThrowsFormatException(int bytesRemoved)
    {
        // The 16-byte first value keeps the header count plausible for every truncation, so
        // each case reaches an in-loop bound of the last header. From the end, the last
        // header is: value payload (bytes 1-3), value length (4-7), key payload (8-10) and
        // key length (11-14).
        byte[] full = OutboxHeaderCodec.Encode(new Headers().Add("a", new byte[16]).Add("key", "val"))!;
        byte[] blob = full.AsSpan(0, full.Length - bytesRemoved).ToArray();

        await Assert.That(() => OutboxHeaderCodec.Decode(blob)).Throws<FormatException>();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(int.MinValue)]
    [Arguments(int.MaxValue)]
    public async Task Decode_InvalidKeyLength_ThrowsFormatException(int keyLength)
    {
        byte[] blob = OutboxHeaderCodec.Encode(new Headers().Add("a", "b"))!;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(5), keyLength);

        await Assert.That(() => OutboxHeaderCodec.Decode(blob)).Throws<FormatException>();
    }

    [Test]
    [Arguments(-2)]
    [Arguments(int.MinValue)]
    [Arguments(int.MaxValue)]
    public async Task Decode_InvalidValueLength_ThrowsFormatException(int valueLength)
    {
        // Layout: version(1) count(4) keyLength(4) "a"(1) valueLength(4) "b"(1).
        byte[] blob = OutboxHeaderCodec.Encode(new Headers().Add("a", "b"))!;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(10), valueLength);

        await Assert.That(() => OutboxHeaderCodec.Decode(blob)).Throws<FormatException>();
    }

    [Test]
    public async Task RoundTrip_PreservesKeysValuesAndOrder()
    {
        Headers headers = new Headers()
            .Add("first", "value-1")
            .Add("second", new byte[] { 1, 2, 3, 255 })
            .Add("null-valued", (byte[]?)null)
            .Add("empty", Array.Empty<byte>())
            .Add("unicode-ключ", "значение");

        Headers decoded = OutboxHeaderCodec.Decode(OutboxHeaderCodec.Encode(headers))!;

        await Assert.That(decoded.Count).IsEqualTo(headers.Count);
        for (int i = 0; i < headers.Count; i++)
        {
            await Assert.That(decoded[i].Key).IsEqualTo(headers[i].Key);
            await Assert.That(decoded[i].IsValueNull).IsEqualTo(headers[i].IsValueNull);
            await Assert.That(decoded[i].Value.ToArray()).IsEquivalentTo(headers[i].Value.ToArray());
        }
    }

    [Test]
    public async Task RoundTrip_DuplicateKeys_PreservesBoth()
    {
        Headers headers = new Headers()
            .Add("dup", "one")
            .Add("dup", "two");

        Headers decoded = OutboxHeaderCodec.Decode(OutboxHeaderCodec.Encode(headers))!;

        await Assert.That(decoded.Count).IsEqualTo(2);
        await Assert.That(decoded[0].Value.ToArray()).IsEquivalentTo("one"u8.ToArray());
        await Assert.That(decoded[1].Value.ToArray()).IsEquivalentTo("two"u8.ToArray());
    }
}
