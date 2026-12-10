using System.Buffers;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Protocol;

public sealed class DetachableBufferWriterTests
{
    [Test]
    public async Task Rent_AfterDispose_ReusesWrapperAndPreservesDetachedBufferOwnership()
    {
        var pool = ArrayPool<byte>.Create();
        var first = DetachableBufferWriter.Rent(pool, initialCapacity: 16);
        Span<byte> span = first.GetSpan(1);
        span[0] = 42;
        first.Advance(1);
        byte[] detached = first.DetachBuffer(out int detachedLength);
        first.Dispose();

        var second = DetachableBufferWriter.Rent(pool, initialCapacity: 16);
        try
        {
            await Assert.That(second).IsSameReferenceAs(first);
            await Assert.That(second.WrittenSpan.Length).IsEqualTo(0);
            await Assert.That(detachedLength).IsEqualTo(1);
            await Assert.That(detached[0]).IsEqualTo((byte)42);
            await Assert.That(second.GetSpan(1).Length).IsGreaterThanOrEqualTo(1);
        }
        finally
        {
            second.Dispose();
            pool.Return(detached);
        }
    }

    [Test]
    public async Task Rent_WhileOutstanding_ReturnsIndependentWriter()
    {
        // Pins the documented single-slot cache invariant: a nested Rent while another
        // writer is outstanding must return a distinct wrapper instead of sharing
        // live state (RecordBatch.cs cache comment).
        var pool = ArrayPool<byte>.Create();
        var outer = DetachableBufferWriter.Rent(pool, initialCapacity: 16);
        var inner = DetachableBufferWriter.Rent(pool, initialCapacity: 16);
        try
        {
            await Assert.That(inner).IsNotSameReferenceAs(outer);

            inner.GetSpan(1)[0] = 2;
            inner.Advance(1);
            await Assert.That(outer.WrittenSpan.Length).IsEqualTo(0);
        }
        finally
        {
            inner.Dispose();
            outer.Dispose();
        }
    }

    [Test]
    public async Task Rent_AfterDisposeWithoutDetach_ReusesClearedWrapper()
    {
        var pool = ArrayPool<byte>.Create();
        var first = DetachableBufferWriter.Rent(pool, initialCapacity: 16);
        first.Advance(1);
        first.Dispose();

        var second = DetachableBufferWriter.Rent(pool, initialCapacity: 16);
        try
        {
            await Assert.That(second).IsSameReferenceAs(first);
            await Assert.That(second.WrittenSpan.Length).IsEqualTo(0);
        }
        finally
        {
            second.Dispose();
        }
    }

    [Test]
    public async Task LimitedWriter_AcceptsBytesUpToTheLimit()
    {
        using var writer = DetachableBufferWriter.Rent(ArrayPool<byte>.Shared, initialCapacity: 16, maxLength: 1000);
        for (int i = 0; i < 10; i++)
        {
            writer.GetSpan(100);
            writer.Advance(100);
        }

        await Assert.That(writer.WrittenSpan.Length).IsEqualTo(1000);
        await Assert.That(writer.LimitExceeded).IsFalse();
    }

    [Test]
    public async Task LimitedWriter_RefusesAByteOverTheLimit()
    {
        var writer = DetachableBufferWriter.Rent(ArrayPool<byte>.Shared, initialCapacity: 16, maxLength: 1000);
        try
        {
            writer.GetSpan(1000);
            writer.Advance(1000);
            writer.GetSpan(1);

            await Assert.That(() => writer.Advance(1)).Throws<BufferLimitExceededException>();
            await Assert.That(writer.LimitExceeded).IsTrue();
            await Assert.That(writer.WrittenSpan.Length).IsEqualTo(1000);
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Test]
    public async Task LimitedWriter_RefusesASizeHintFarPastTheLimitWithoutGrowing()
    {
        var writer = DetachableBufferWriter.Rent(ArrayPool<byte>.Shared, initialCapacity: 16, maxLength: 1000);
        try
        {
            await Assert.That(() => writer.GetSpan(int.MaxValue)).Throws<BufferLimitExceededException>();
            await Assert.That(writer.LimitExceeded).IsTrue();
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Test]
    public async Task Rent_AfterLimitExceeded_StartsWithAClearFlagAndNewLimit()
    {
        var limited = DetachableBufferWriter.Rent(ArrayPool<byte>.Shared, initialCapacity: 16, maxLength: 10);
        limited.GetSpan(10);
        limited.Advance(10);
        limited.GetSpan(1);
        await Assert.That(() => limited.Advance(1)).Throws<BufferLimitExceededException>();
        limited.Dispose();

        var unlimited = DetachableBufferWriter.Rent(ArrayPool<byte>.Shared, initialCapacity: 16);
        try
        {
            unlimited.GetSpan(4096);
            unlimited.Advance(4096);

            await Assert.That(unlimited.LimitExceeded).IsFalse();
            await Assert.That(unlimited.WrittenSpan.Length).IsEqualTo(4096);
        }
        finally
        {
            unlimited.Dispose();
        }
    }
}
