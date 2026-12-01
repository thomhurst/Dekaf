using Dekaf.Networking;

namespace Dekaf.Tests.Unit.Networking;

public class PipeMemoryPoolTests
{
    [Test]
    // The process-wide Create cache evicts FIFO; any ConnectionPool construction can insert a
    // configuration and evict this one between the two Create calls.
    [NotInParallel]
    public async Task Create_SharesPoolsByConfiguration()
    {
        var first = PipeMemoryPool.Create(maxArrayLength: 1024 * 1024, maxArraysPerBucket: 17);
        var same = PipeMemoryPool.Create(maxArrayLength: 1024 * 1024, maxArraysPerBucket: 17);
        var different = PipeMemoryPool.Create(maxArrayLength: 1024 * 1024, maxArraysPerBucket: 18);

        await Assert.That(first).IsSameReferenceAs(same);
        await Assert.That(first).IsNotSameReferenceAs(different);
    }

    [Test]
    // Floods the process-wide Create cache, evicting configurations other cache-sharing tests rely on.
    [NotInParallel("PipeMemoryPoolCache")]
    public async Task Create_BoundsSharedConfigurationCache()
    {
        for (int i = 1; i <= 32; i++)
        {
            _ = PipeMemoryPool.Create(maxArrayLength: 1024 * 1024, maxArraysPerBucket: i);
        }

        await Assert.That(PipeMemoryPool.SharedPoolCount).IsEqualTo(16);
    }

    [Test]
    public async Task Rent_ReturnsMemoryOwner_WithRequestedSize()
    {
        using var pool = new PipeMemoryPool();

        using System.Buffers.IMemoryOwner<byte> owner = pool.Rent(1024);

        await Assert.That(owner.Memory.Length).IsGreaterThanOrEqualTo(1024);
    }

    [Test]
    public async Task Rent_DefaultSize_ReturnsAtLeast4096()
    {
        using var pool = new PipeMemoryPool();

        using System.Buffers.IMemoryOwner<byte> owner = pool.Rent();

        await Assert.That(owner.Memory.Length).IsGreaterThanOrEqualTo(4096);
    }

    [Test]
    public async Task Rent_AfterDispose_ThrowsObjectDisposedException()
    {
        var pool = new PipeMemoryPool();
        pool.Dispose();

        await Assert.That(() => pool.Rent(1024)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task MemoryOwner_Dispose_DoesNotThrow()
    {
        using var pool = new PipeMemoryPool();
        System.Buffers.IMemoryOwner<byte> owner = pool.Rent(1024);

        // Should not throw
        owner.Dispose();

        // Double dispose should also not throw
        owner.Dispose();

        // If we got here without throwing, the test passed
        await Task.CompletedTask;
    }

    [Test]
    public async Task MemoryOwner_AfterDispose_ThrowsObjectDisposedException()
    {
        using var pool = new PipeMemoryPool();
        System.Buffers.IMemoryOwner<byte> owner = pool.Rent(1024);
        owner.Dispose();

        await Assert.That(() => _ = owner.Memory).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task Rent_BufferExceedingMaxArrayLength_FallsThrough()
    {
        using var pool = new PipeMemoryPool();

        // Request larger than default maxArrayLength (4 MB) — falls through to new allocation
        using System.Buffers.IMemoryOwner<byte> owner = pool.Rent(5 * 1024 * 1024);

        await Assert.That(owner.Memory.Length).IsGreaterThanOrEqualTo(5 * 1024 * 1024);
    }

    [Test]
    public async Task MultipleRents_ReturnIndependentBuffers()
    {
        using var pool = new PipeMemoryPool();

        using System.Buffers.IMemoryOwner<byte> owner1 = pool.Rent(1024);
        using System.Buffers.IMemoryOwner<byte> owner2 = pool.Rent(1024);

        // Write to both - they should be independent buffers
        owner1.Memory.Span[0] = 0xAA;
        owner2.Memory.Span[0] = 0xBB;

        await Assert.That(owner1.Memory.Span[0]).IsEqualTo((byte)0xAA);
        await Assert.That(owner2.Memory.Span[0]).IsEqualTo((byte)0xBB);
    }

    [Test]
    public async Task Rent_ReusesWrapperAfterDispose()
    {
        using var pool = new PipeMemoryPool();

        // Rent and dispose to seed the wrapper pool
        System.Buffers.IMemoryOwner<byte> owner1 = pool.Rent(1024);
        owner1.Dispose();

        // Second rent should reuse the wrapper (no new allocation)
        System.Buffers.IMemoryOwner<byte> owner2 = pool.Rent(2048);
        await Assert.That(owner2.Memory.Length).IsGreaterThanOrEqualTo(2048);
        owner2.Dispose();
    }

    [Test]
    public async Task Rent_ReusedWrapper_HasFreshBuffer()
    {
        using var pool = new PipeMemoryPool();

        // Rent, write data, dispose
        System.Buffers.IMemoryOwner<byte> owner1 = pool.Rent(1024);
        owner1.Memory.Span[0] = 0xFF;
        owner1.Dispose();

        // Rent again - should get a valid buffer
        System.Buffers.IMemoryOwner<byte> owner2 = pool.Rent(1024);
        await Assert.That(owner2.Memory.Length).IsGreaterThanOrEqualTo(1024);

        // Write to verify it's usable
        owner2.Memory.Span[0] = 0xAA;
        await Assert.That(owner2.Memory.Span[0]).IsEqualTo((byte)0xAA);
        owner2.Dispose();
    }

    [Test]
    public async Task Rent_ConcurrentRentDispose_DoesNotCorrupt()
    {
        using var pool = new PipeMemoryPool();
        int iterations = 1000;
        var tasks = new Task[4];

        for (int t = 0; t < tasks.Length; t++)
        {
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < iterations; i++)
                {
                    System.Buffers.IMemoryOwner<byte> owner = pool.Rent(1024);
                    owner.Memory.Span[0] = (byte)(i & 0xFF);
                    owner.Dispose();
                }
            });
        }

        await Task.WhenAll(tasks);

        // Verify pool is still functional
        using System.Buffers.IMemoryOwner<byte> finalOwner = pool.Rent(1024);
        await Assert.That(finalOwner.Memory.Length).IsGreaterThanOrEqualTo(1024);
    }

    [Test]
    public async Task Pool_WorksWithPipeOptions()
    {
        using var pool = new PipeMemoryPool();

        // Verify the pool can be used with PipeOptions (the actual use case)
        var pipeOptions = new System.IO.Pipelines.PipeOptions(
            pool: pool,
            minimumSegmentSize: 4096,
            pauseWriterThreshold: 65536,
            resumeWriterThreshold: 32768);

        var pipe = new System.IO.Pipelines.Pipe(pipeOptions);

        // Write some data
        Memory<byte> memory = pipe.Writer.GetMemory(100);
        memory.Span[0] = 42;
        pipe.Writer.Advance(1);
        await pipe.Writer.FlushAsync();

        // Read it back
        System.IO.Pipelines.ReadResult result = await pipe.Reader.ReadAsync();
        await Assert.That(result.Buffer.Length).IsEqualTo(1);
        await Assert.That(result.Buffer.First.Span[0]).IsEqualTo((byte)42);
        pipe.Reader.AdvanceTo(result.Buffer.End);

        // Complete both ends
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }
}
