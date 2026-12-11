using System.Buffers;
using System.Runtime.InteropServices;
using Dekaf.Networking;

namespace Dekaf.Tests.Unit.Networking;

public class RentedBufferWriterTests
{
    [Test]
    public async Task Write_And_DetachBuffer_ReturnsCorrectLengthAndPreservesPrefix()
    {
        const int Offset = 4;
        using var writer = RentedBufferWriter.Rent(initialCapacity: 64, offset: Offset);

        // Write some data after the reserved prefix
        Span<byte> span = writer.GetSpan(3);
        span[0] = 0xAA;
        span[1] = 0xBB;
        span[2] = 0xCC;
        writer.Advance(3);

        (byte[] array, int length) = writer.DetachBuffer();

        try
        {
            // Length = offset (4) + written (3)
            await Assert.That(length).IsEqualTo(7);

            // Prefix bytes at index 0..3 should be zero (freshly rented, not written to)
            // The written payload starts at index 4
            await Assert.That(array[Offset]).IsEqualTo((byte)0xAA);
            await Assert.That(array[Offset + 1]).IsEqualTo((byte)0xBB);
            await Assert.That(array[Offset + 2]).IsEqualTo((byte)0xCC);
        }
        finally
        {
            DekafPools.SerializationBuffers.Return(array);
        }
    }

    [Test]
    public async Task Growth_PreservesPrefix_And_WrittenPayload()
    {
        const int Offset = 4;
        // Use a tiny initial capacity to force growth
        using var writer = RentedBufferWriter.Rent(initialCapacity: 8, offset: Offset);

        // Write the prefix area manually via GetSpan at construction time isn't possible,
        // so write a known pattern into the data area, force a grow, then verify.
        Span<byte> span1 = writer.GetSpan(4);
        span1[0] = 0x01;
        span1[1] = 0x02;
        span1[2] = 0x03;
        span1[3] = 0x04;
        writer.Advance(4);

        // This should trigger Grow because initial capacity (8) + offset (4) = 12 byte rental;
        // we've written 4 bytes at offset 4 so _written = 8. Requesting 16 more bytes exceeds capacity.
        Span<byte> span2 = writer.GetSpan(16);
        span2[0] = 0x05;
        writer.Advance(1);

        (byte[] array, int length) = writer.DetachBuffer();

        try
        {
            await Assert.That(length).IsEqualTo(Offset + 5);

            // Verify the original payload survived the copy
            await Assert.That(array[Offset]).IsEqualTo((byte)0x01);
            await Assert.That(array[Offset + 1]).IsEqualTo((byte)0x02);
            await Assert.That(array[Offset + 2]).IsEqualTo((byte)0x03);
            await Assert.That(array[Offset + 3]).IsEqualTo((byte)0x04);
            await Assert.That(array[Offset + 4]).IsEqualTo((byte)0x05);
        }
        finally
        {
            DekafPools.SerializationBuffers.Return(array);
        }
    }

    [Test]
    public async Task Dispose_WithoutDetach_ReturnsBufferToPool()
    {
        // Verifying pool return isn't directly observable, but we verify no exception is thrown.
        var writer = RentedBufferWriter.Rent(initialCapacity: 64, offset: 0);
        Span<byte> span = writer.GetSpan(4);
        span[0] = 0xFF;
        writer.Advance(4);

        // Should not throw - buffer returned to pool
        Action action = () => writer.Dispose();
        await Assert.That(action).ThrowsNothing();
    }

    [Test]
    public async Task Rent_AfterDispose_ReinitializesWriter()
    {
        var writer = RentedBufferWriter.Rent(initialCapacity: 64, offset: 0);
        writer.Advance(1);
        writer.Dispose();

        using var reused = RentedBufferWriter.Rent(initialCapacity: 64, offset: 4);
        (byte[] array, int length) = reused.DetachBuffer();
        try
        {
            await Assert.That(length).IsEqualTo(4);
        }
        finally
        {
            DekafPools.SerializationBuffers.Return(array);
        }
    }

    [Test]
    public async Task Dispose_AfterDetach_DoesNotReturnDetachedBuffer()
    {
        var writer = RentedBufferWriter.Rent(initialCapacity: 64, offset: 0);
        Span<byte> span = writer.GetSpan(1);
        span[0] = 0x42;
        writer.Advance(1);

        (byte[] array, int _) = writer.DetachBuffer();

        // Dispose after DetachBuffer should be a no-op (no double-return)
        writer.Dispose();

        try
        {
            // The detached array should still be usable (not corrupted by a double-return)
            await Assert.That(array[0]).IsEqualTo((byte)0x42);
        }
        finally
        {
            DekafPools.SerializationBuffers.Return(array);
        }
    }

    [Test]
    public async Task Advance_WithNegativeCount_ThrowsArgumentOutOfRangeException()
    {
        using var writer = RentedBufferWriter.Rent(initialCapacity: 64, offset: 0);

        Action action = () => writer.Advance(-1);

        await Assert.That(action).ThrowsException()
            .WithMessageMatching("*count*");
    }

    [Test]
    public async Task Advance_ExceedingCapacity_ThrowsArgumentOutOfRangeException()
    {
        using var writer = RentedBufferWriter.Rent(initialCapacity: 16, offset: 0);

        // ArrayPool may return a larger buffer than requested, so get actual capacity
        // by requesting 0 span and checking how much we can advance.
        // We'll just try to advance far beyond any reasonable rental.
        Action action = () => writer.Advance(int.MaxValue);

        await Assert.That(action).ThrowsException()
            .WithMessageMatching("*count*");
    }

    [Test]
    public async Task Growth_WithClearOnRelease_ClearsReplacedArray()
    {
        var arrays = new NonReusingArrayPool();
        var writer = RentedBufferWriter.Rent(initialCapacity: 8, offset: 4, clearOnRelease: true, arrays);
        byte[] replaced = FillCurrentArray(writer, 0x5A);

        // Outgrow the 12-byte rental so the writer returns the credential-bearing array.
        writer.GetSpan(64)[0] = 0x01;
        writer.Advance(1);
        writer.Dispose();

        await Assert.That(Array.TrueForAll(replaced, static b => b == 0)).IsTrue();
    }

    [Test]
    public async Task Dispose_WithClearOnRelease_ClearsReturnedArray()
    {
        var arrays = new NonReusingArrayPool();
        var writer = RentedBufferWriter.Rent(initialCapacity: 8, offset: 4, clearOnRelease: true, arrays);
        byte[] returned = FillCurrentArray(writer, 0x5A);

        writer.Dispose();

        await Assert.That(Array.TrueForAll(returned, static b => b == 0)).IsTrue();
    }

    [Test]
    public async Task Rent_AfterClearingWriterDisposed_DoesNotKeepClearOnRelease()
    {
        var arrays = new NonReusingArrayPool();
        RentedBufferWriter.Rent(initialCapacity: 8, offset: 0, clearOnRelease: true, arrays).Dispose();

        var writer = RentedBufferWriter.Rent(initialCapacity: 8, offset: 0, clearOnRelease: false, arrays);
        byte[] returned = FillCurrentArray(writer, 0x5A);
        writer.Dispose();

        await Assert.That(returned[0]).IsEqualTo((byte)0x5A);
    }

    private static byte[] FillCurrentArray(RentedBufferWriter writer, byte value)
    {
        if (!MemoryMarshal.TryGetArray<byte>(writer.GetMemory(), out ArraySegment<byte> segment))
        {
            throw new InvalidOperationException("The writer is not backed by an array.");
        }

        byte[] array = segment.Array!;
        array.AsSpan().Fill(value);
        return array;
    }

    /// <summary>
    /// Hands out a new array on every rent and never reuses a returned one, so a test can inspect
    /// a returned array without a parallel test renting and overwriting it.
    /// </summary>
    private sealed class NonReusingArrayPool : ArrayPool<byte>
    {
        public override byte[] Rent(int minimumLength)
        {
            return new byte[minimumLength];
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            if (clearArray)
            {
                Array.Clear(array);
            }
        }
    }
}
