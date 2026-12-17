using System.Buffers;
using Dekaf.Protocol;
using Dekaf.Serialization;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Serialization;

public class HeaderRecordStructTests
{
    [Test]
    public async Task Constructor_ByteArray_SetsKeyAndValue()
    {
        byte[] value = "hello"u8.ToArray();
        var header = new Header("key", value);
        await Assert.That(header.Key).IsEqualTo("key");
        await Assert.That(header.GetValueAsString()).IsEqualTo("hello");
    }

    [Test]
    public async Task Constructor_NullByteArray_SetsIsValueNull()
    {
        var header = new Header("key", (byte[]?)null);
        await Assert.That(header.Key).IsEqualTo("key");
        await Assert.That(header.IsValueNull).IsTrue();
    }

    [Test]
    public async Task Constructor_ReadOnlyMemory_SetsValue()
    {
        byte[] data = "hello"u8.ToArray();
        var memory = new ReadOnlyMemory<byte>(data);
        var header = new Header("key", memory);
        await Assert.That(header.Key).IsEqualTo("key");
        await Assert.That(header.GetValueAsString()).IsEqualTo("hello");
        await Assert.That(header.IsValueNull).IsFalse();
    }

    [Test]
    public async Task Constructor_ReadOnlyMemory_WithIsNullTrue_SetsIsValueNull()
    {
        var header = new Header("key", ReadOnlyMemory<byte>.Empty, isNull: true);
        await Assert.That(header.IsValueNull).IsTrue();
    }

    [Test]
    public async Task Conversions_ExplicitNull_SkipNonEmptyMemoryManagerSlice()
    {
        using var manager = new NonArrayMemoryManager("[héllo]"u8.ToArray());
        byte[] expected = "héllo"u8.ToArray();
        ReadOnlyMemory<byte> slice = manager.Memory.Slice(1, expected.Length);
        int initialReads = manager.GetSpanCalls;

        var header = new Header("key", slice, isNull: true);

        await Assert.That(header.GetValueAsArray()).IsNull();
        await Assert.That(header.GetValueAsString()).IsNull();
        await Assert.That(header.ToString()).IsEqualTo("key=(null)");
        await Assert.That(manager.GetSpanCalls).IsEqualTo(initialReads);

        var control = new Header("key", slice, isNull: false);

        await Assert.That(control.GetValueAsArray()!).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(control.GetValueAsString()).IsEqualTo("héllo");
        await Assert.That(control.ToString()).IsEqualTo("key=héllo");
        await Assert.That(manager.GetSpanCalls).IsGreaterThan(initialReads);
    }

    [Test]
    public async Task IsValueNull_NonNullValue_ReturnsFalse()
    {
        var header = new Header("key", "value"u8.ToArray());
        await Assert.That(header.IsValueNull).IsFalse();
    }

    [Test]
    public async Task IsValueNull_NullValue_ReturnsTrue()
    {
        var header = new Header("key", (byte[]?)null);
        await Assert.That(header.IsValueNull).IsTrue();
    }

    [Test]
    public async Task GetValueAsArray_WholeArray_IsolatesWritesInBothDirections()
    {
        byte[] data = [1, 2, 3];
        var header = new Header("key", data);

        byte[]? copy = header.GetValueAsArray();

        await Assert.That(copy).IsNotNull();
        await Assert.That(copy!).IsEquivalentTo(data, CollectionOrdering.Matching);

        copy![0] = 9;
        await Assert.That(data[0]).IsEqualTo((byte)1);

        data[1] = 8;
        await Assert.That(copy[1]).IsEqualTo((byte)2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetValueAsArray_Slice_ReturnsOnlySelectedBytesInOrder(bool useMemoryManager)
    {
        byte[] data = [0xAA, 3, 1, 2, 0xBB];
        using NonArrayMemoryManager? manager = useMemoryManager ? new NonArrayMemoryManager(data) : null;
        Memory<byte> memory = manager?.Memory ?? data.AsMemory();
        var header = new Header("key", memory.Slice(1, 3));

        byte[]? result = header.GetValueAsArray();

        await Assert.That(result).IsNotNull();
        byte[] expected = [3, 1, 2];
        await Assert.That(result!).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task GetValueAsArray_EmptySlice_ReturnsNonNullEmptyArray()
    {
        byte[] data = [1, 2];
        var header = new Header("key", data.AsMemory(1, 0));

        byte[]? result = header.GetValueAsArray();

        await Assert.That(result).IsNotNull();
        await Assert.That(result!).IsEmpty();
    }

    [Test]
    public async Task GetValueAsArray_Null_ReturnsNull()
    {
        var header = new Header("key", (byte[]?)null);
        byte[]? result = header.GetValueAsArray();
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task GetValueAsString_NonNull_ReturnsUtf8String()
    {
        var header = new Header("key", "hello world"u8.ToArray());
        string? result = header.GetValueAsString();
        await Assert.That(result).IsEqualTo("hello world");
    }

    [Test]
    public async Task GetValueAsString_ReadOnlyMemorySlice_ReturnsSlice()
    {
        byte[] bytes = "xxhello worldyy"u8.ToArray();
        var header = new Header("key", bytes.AsMemory(2, 11));
        string? result = header.GetValueAsString();
        await Assert.That(result).IsEqualTo("hello world");
    }

    [Test]
    public async Task GetValueAsString_MemoryManagerSlice_ReturnsSlice()
    {
        byte[] bytes = "xxhéllo 世界yy"u8.ToArray();
        using var manager = new NonArrayMemoryManager(bytes);
        var header = new Header("key", manager.Memory.Slice(2, bytes.Length - 4));

        string? result = header.GetValueAsString();

        await Assert.That(result).IsEqualTo("héllo 世界");
    }

    [Test]
    public async Task GetValueAsString_EmptyMemoryManager_ReturnsEmptyString()
    {
        using var manager = new NonArrayMemoryManager([]);
        var header = new Header("key", manager.Memory);

        string? result = header.GetValueAsString();

        await Assert.That(result).IsEmpty();
    }

    [Test]
    public async Task GetValueAsString_Null_ReturnsNull()
    {
        var header = new Header("key", (byte[]?)null);
        string? result = header.GetValueAsString();
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ToString_WithValue_ReturnsKeyEqualsValue()
    {
        var header = new Header("key", "value"u8.ToArray());
        string result = header.ToString();
        await Assert.That(result).IsEqualTo("key=value");
    }

    [Test]
    public async Task ToString_WithNullValue_ReturnsKeyEqualsNull()
    {
        var header = new Header("key", (byte[]?)null);
        string result = header.ToString();
        await Assert.That(result).IsEqualTo("key=(null)");
    }

    [Test]
    public async Task Equality_SameKeyAndValue_AreEqual()
    {
        byte[] data = "value"u8.ToArray();
        var header1 = new Header("key", data);
        var header2 = new Header("key", data);
        await Assert.That(header1).IsEqualTo(header2);
    }

    [Test]
    public async Task Equality_DifferentKey_AreNotEqual()
    {
        byte[] data = "value"u8.ToArray();
        var header1 = new Header("key1", data);
        var header2 = new Header("key2", data);
        await Assert.That(header1).IsNotEqualTo(header2);
    }

    [Test]
    public async Task Write_LongUtf8Key_RoundTrips()
    {
        string key = new string('x', 140) + "-é";
        Header parsed = RoundTrip(new Header(key, "value"u8.ToArray()));

        await Assert.That(parsed.Key).IsEqualTo(key);
        await Assert.That(parsed.GetValueAsString()).IsEqualTo("value");
    }

    [Test]
    public async Task Read_RepeatedKeyBytes_ReusesCachedString()
    {
        string key = "trace-id-" + Guid.NewGuid().ToString("N");

        Header first = RoundTrip(new Header(key, "one"u8.ToArray()));
        Header second = RoundTrip(new Header(key, "two"u8.ToArray()));

        await Assert.That(second.Key).IsSameReferenceAs(first.Key);
    }

    private static Header RoundTrip(Header header)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        HeaderProtocol.Write(in header, ref writer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        return HeaderProtocol.Read(ref reader, bodyEnd: buffer.WrittenCount);
    }

    private sealed class NonArrayMemoryManager(byte[] bytes) : MemoryManager<byte>
    {
        public int GetSpanCalls
        {
            get; private set;
        }

        public override Span<byte> GetSpan()
        {
            GetSpanCalls++;
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            throw new NotSupportedException();
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
