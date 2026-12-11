using Dekaf.Networking;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Networking;

public class ResponseBufferPoolTests
{
    [Test]
    public async Task Default_HasExpectedMaxArrayLength()
    {
        await Assert.That(ResponseBufferPool.Default.MaxArrayLength)
            .IsEqualTo(ResponseBufferPool.DefaultMaxArrayLength);
    }

    [Test]
    public async Task Create_WithSmallFetchMaxBytes_UsesDefaultMinimum()
    {
        // FetchMaxBytes of 1 MB + 1 MB overhead = 2 MB, which is below the 16 MB default
        var pool = ResponseBufferPool.Create(1 * 1024 * 1024);

        await Assert.That(pool.MaxArrayLength)
            .IsEqualTo(ResponseBufferPool.DefaultMaxArrayLength);
        await Assert.That(pool).IsSameReferenceAs(ResponseBufferPool.Default);
    }

    [Test]
    public async Task Create_WithDefaultFetchMaxBytes_ScalesAboveDefault()
    {
        // Default FetchMaxBytes is 52428800 (50 MB) + 1 MB overhead = ~51 MB
        const int DefaultFetchMaxBytes = 52428800;
        var pool = ResponseBufferPool.Create(DefaultFetchMaxBytes);

        int expected = DefaultFetchMaxBytes + ResponseBufferPool.ProtocolOverheadBytes;

        await Assert.That(pool.MaxArrayLength).IsEqualTo(expected);
    }

    [Test]
    public async Task Create_WithLargeFetchMaxBytes_ScalesAccordingly()
    {
        // 6 partitions x 4 MB = 24 MB fetch response; FetchMaxBytes would be set to 24 MB
        const int FetchMaxBytes = 24 * 1024 * 1024;
        var pool = ResponseBufferPool.Create(FetchMaxBytes);

        int expected = FetchMaxBytes + ResponseBufferPool.ProtocolOverheadBytes;

        await Assert.That(pool.MaxArrayLength).IsEqualTo(expected);
    }

    [Test]
    public async Task Create_WithSameFetchMaxBytes_ReturnsSharedInstance()
    {
        const int FetchMaxBytes = 24 * 1024 * 1024;

        var first = ResponseBufferPool.Create(FetchMaxBytes);
        var second = ResponseBufferPool.Create(FetchMaxBytes);

        await Assert.That(first).IsSameReferenceAs(second);
    }

    [Test]
    public async Task Create_WithFetchMaxBytesInSameMiBTier_ReturnsSharedInstance()
    {
        const int BaseFetchMaxBytes = 24 * 1024 * 1024;

        var first = ResponseBufferPool.Create(BaseFetchMaxBytes + 1);
        var second = ResponseBufferPool.Create(BaseFetchMaxBytes + 512 * 1024);

        await Assert.That(first.MaxArrayLength).IsEqualTo(26 * 1024 * 1024);
        await Assert.That(first).IsSameReferenceAs(second);
    }

    [Test]
    public async Task Create_WithDifferentMiBTiers_ReturnsDifferentInstances()
    {
        var first = ResponseBufferPool.Create(24 * 1024 * 1024);
        var second = ResponseBufferPool.Create(25 * 1024 * 1024);

        await Assert.That(first).IsNotSameReferenceAs(second);
    }

    [Test]
    public async Task Create_WithExactDefaultThreshold_UsesDefault()
    {
        // FetchMaxBytes such that fetchMaxBytes + overhead == DefaultMaxArrayLength
        int fetchMaxBytes = ResponseBufferPool.DefaultMaxArrayLength - ResponseBufferPool.ProtocolOverheadBytes;
        var pool = ResponseBufferPool.Create(fetchMaxBytes);

        await Assert.That(pool.MaxArrayLength)
            .IsEqualTo(ResponseBufferPool.DefaultMaxArrayLength);
    }

    [Test]
    public async Task Pool_CanRentAndReturnArrays()
    {
        var pool = ResponseBufferPool.Create(20 * 1024 * 1024);
        byte[] array = pool.Pool.Rent(1024);

        await Assert.That(array).IsNotNull();
        await Assert.That(array.Length).IsGreaterThanOrEqualTo(1024);

        // Should not throw
        pool.Pool.Return(array);
    }

    [Test]
    public async Task Pool_CanRentArraysUpToMaxLength()
    {
        const int FetchMaxBytes = 32 * 1024 * 1024;
        var pool = ResponseBufferPool.Create(FetchMaxBytes);

        // Should be able to rent an array at the max size without falling back to new byte[]
        byte[] array = pool.Pool.Rent(pool.MaxArrayLength);

        await Assert.That(array).IsNotNull();
        await Assert.That(array.Length).IsGreaterThanOrEqualTo(pool.MaxArrayLength);

        pool.Pool.Return(array);
    }

    [Test]
    public async Task NativePool_ReusesReturnedLargeBuffer()
    {
        var pool = new ResponseBufferPool(1024 * 1024, managedArraysPerBucket: 1);
        NativeResponseBuffer first = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        nint address = first.Address;
        first.GetSpan()[0] = 42;

        var response = new PooledResponseBuffer(first, ResponseBufferPool.NativeMemoryThresholdBytes);
        await Assert.That(response.Data.Span[0]).IsEqualTo((byte)42);
        response.Dispose();

        NativeResponseBuffer second = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        await Assert.That(second.Address).IsEqualTo(address);
        second.Return();
    }

    [Test]
    public async Task NativePool_RentAndReturnOfRetainedBuffer_DoNotAllocate()
    {
        var pool = new ResponseBufferPool(1024 * 1024, managedArraysPerBucket: 1);
        pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes).Return();

        // The NativeResponseBuffer wrapper pool is process-wide, so a parallel test can take the
        // warmed wrapper and force one wrapper allocation. Keep the best of three windows: an
        // allocation per return shows up in every window, a borrowed wrapper does not.
        long allocated = long.MaxValue;
        for (int attempt = 0; attempt < 3 && allocated != 0; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes).Return();
            }

            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        pool.TrimNativeBuffers();

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    [Arguments(1, ResponseBufferPool.MinNativeBucketCapacity)]
    [Arguments(ResponseBufferPool.NativeMemoryThresholdBytes, ResponseBufferPool.MinNativeBucketCapacity)]
    [Arguments(ResponseBufferPool.MinNativeBucketCapacity, ResponseBufferPool.MinNativeBucketCapacity)]
    [Arguments(ResponseBufferPool.MinNativeBucketCapacity + 1, ResponseBufferPool.MinNativeBucketCapacity * 2)]
    [Arguments(ResponseBufferPool.MaxNativeBucketCapacity / 2 + 1, ResponseBufferPool.MaxNativeBucketCapacity)]
    [Arguments(ResponseBufferPool.MaxNativeBucketCapacity, ResponseBufferPool.MaxNativeBucketCapacity)]
    public async Task GetNativeBucketCapacity_RoundsUpToPowerOfTwoBucket(int minimumLength, int expected)
    {
        await Assert.That(ResponseBufferPool.GetNativeBucketCapacity(minimumLength)).IsEqualTo(expected);
    }

    [Test]
    public async Task NativePool_BoundsRetentionAcrossSizeBuckets()
    {
        var pool = new ResponseBufferPool(
            1024 * 1024,
            managedArraysPerBucket: 4,
            maxRetainedNativeBuffers: 1);
        NativeResponseBuffer first = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        NativeResponseBuffer second = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes * 2);

        first.Return();
        second.Return();

        await Assert.That(pool.RetainedNativeBufferCount).IsEqualTo(1)
            .Because("the pipeline working-set allowance is global, not per size bucket");
    }

    [Test]
    public async Task NativePool_ConcurrentRentAndReturn_NeverHandsOutABufferTwice()
    {
        var pool = new ResponseBufferPool(
            1024 * 1024,
            managedArraysPerBucket: 4,
            maxRetainedNativeBuffers: 3);
        var owned = new System.Collections.Concurrent.ConcurrentDictionary<IntPtr, byte>();
        int duplicates = 0;

        var workers = new Task[Math.Max(4, Environment.ProcessorCount)];
        for (int worker = 0; worker < workers.Length; worker++)
        {
            int length = ResponseBufferPool.NativeMemoryThresholdBytes * (1 + (worker % 2));
            workers[worker] = Task.Run(() =>
            {
                for (int i = 0; i < 2_000; i++)
                {
                    NativeResponseBuffer buffer = pool.RentNative(length);
                    if (!owned.TryAdd(buffer.Address, 0))
                    {
                        Interlocked.Increment(ref duplicates);
                    }

                    owned.TryRemove(buffer.Address, out _);
                    buffer.Return();
                }
            });
        }

        await Task.WhenAll(workers);
        int retained = pool.RetainedNativeBufferCount;
        int released = pool.TrimNativeBuffers();

        await Assert.That(duplicates).IsEqualTo(0);
        await Assert.That(retained).IsLessThanOrEqualTo(3);
        await Assert.That(released).IsEqualTo(retained);
        await Assert.That(pool.RetainedNativeBufferCount).IsEqualTo(0);
    }

    [Test]
    public async Task NativePool_TrimReleasesAllDormantBuffers()
    {
        var pool = new ResponseBufferPool(1024 * 1024, managedArraysPerBucket: 4);
        NativeResponseBuffer first = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        NativeResponseBuffer second = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes * 2);
        first.Return();
        second.Return();

        int released = pool.TrimNativeBuffers();

        await Assert.That(released).IsEqualTo(2);
        await Assert.That(pool.RetainedNativeBufferCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(89, 90, false)]
    [Arguments(90, 90, true)]
    [Arguments(91, 90, true)]
    [Arguments(1, 0, false)]
    public async Task NativePool_HighMemoryLoadUsesRuntimeThreshold(
        long memoryLoadBytes,
        long highMemoryLoadThresholdBytes,
        bool expected)
    {
        await Assert.That(ResponseBufferPool.IsHighMemoryLoad(
                memoryLoadBytes,
                highMemoryLoadThresholdBytes))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task NativePool_MemoryPressureTrimsAndSuspendsRetention()
    {
        var pool = new ResponseBufferPool(1024 * 1024, managedArraysPerBucket: 2);
        NativeResponseBuffer dormant = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        dormant.Return();

        pool.UpdateNativeMemoryPressure(memoryLoadBytes: 90, highMemoryLoadThresholdBytes: 90);

        await Assert.That(pool.RetainedNativeBufferCount).IsEqualTo(0);
        NativeResponseBuffer underPressure = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        underPressure.Return();
        await Assert.That(pool.RetainedNativeBufferCount).IsEqualTo(0);

        pool.UpdateNativeMemoryPressure(memoryLoadBytes: 89, highMemoryLoadThresholdBytes: 90);
        NativeResponseBuffer recovered = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        recovered.Return();
        await Assert.That(pool.RetainedNativeBufferCount).IsEqualTo(1);
        pool.TrimNativeBuffers();
    }

    [Test]
    public async Task NativeBuffer_TransferOwnershipReturnsBufferOnce()
    {
        var pool = new ResponseBufferPool(1024 * 1024, managedArraysPerBucket: 1);
        NativeResponseBuffer native = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        nint address = native.Address;
        native.GetSpan()[0] = 99;
        var response = new PooledResponseBuffer(native, ResponseBufferPool.NativeMemoryThresholdBytes);

        PooledResponseMemory memory = response.TransferOwnership();
        await Assert.That(memory.Memory.Span[0]).IsEqualTo((byte)99);
        memory.Dispose();
        memory.Dispose();

        NativeResponseBuffer reused = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        await Assert.That(reused.Address).IsEqualTo(address);
        reused.Return();
    }

    [Test]
    public async Task NativeBuffer_SlicedMemoryCopyPreservesOffset()
    {
        var pool = new ResponseBufferPool(1024 * 1024, managedArraysPerBucket: 1);
        NativeResponseBuffer native = pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes);
        native.GetSpan().Clear();
        byte[] source = new byte[] { 10, 20, 30, 40 };

        source.AsMemory().CopyTo(native.Memory.Slice(4092, source.Length));

        await Assert.That(native.GetSpan()[4091]).IsEqualTo((byte)0);
        await Assert.That(native.GetSpan().Slice(4092, source.Length).ToArray()).IsEquivalentTo(source);
        native.Return();
    }

    [Test]
    public async Task PooledResponseBuffer_ReturnsToCorrectPool()
    {
        var pool = ResponseBufferPool.Create(20 * 1024 * 1024);
        byte[] array = pool.Pool.Rent(1024);

        var buffer = new PooledResponseBuffer(array, 1024, isPooled: true, pool: pool);

        // Dispose should return to the pool's ArrayPool, not throw
        buffer.Dispose();

        // Verify the pool is functional after return
        byte[] array2 = pool.Pool.Rent(1024);
        await Assert.That(array2).IsNotNull();
        pool.Pool.Return(array2);
    }

    [Test]
    public async Task PooledResponseBuffer_SlicePreservesPool()
    {
        var pool = ResponseBufferPool.Create(20 * 1024 * 1024);
        byte[] array = pool.Pool.Rent(1024);

        // Write test data
        array[10] = 42;

        var buffer = new PooledResponseBuffer(array, 1024, isPooled: true, pool: pool);
        PooledResponseBuffer sliced = buffer.Slice(10);

        await Assert.That(sliced.Data.Span[0]).IsEqualTo((byte)42);

        // Disposing the slice should return to the correct pool
        sliced.Dispose();
    }

    [Test]
    public async Task PooledResponseBuffer_TransferOwnershipPreservesPool()
    {
        var pool = ResponseBufferPool.Create(20 * 1024 * 1024);
        byte[] array = pool.Pool.Rent(1024);
        array[0] = 99;

        var buffer = new PooledResponseBuffer(array, 1024, isPooled: true, pool: pool);
        PooledResponseMemory memory = buffer.TransferOwnership();

        await Assert.That(memory.Memory.Span[0]).IsEqualTo((byte)99);

        // Disposing the transferred memory should return to the correct pool
        memory.Dispose();
    }

    [Test]
    public async Task PooledResponseBuffer_TransferOwnershipReusesMemoryWrapper()
    {
        var pool = ResponseBufferPool.Create(20 * 1024 * 1024);
        byte[] firstArray = pool.Pool.Rent(1024);
        var firstBuffer = new PooledResponseBuffer(firstArray, 1024, isPooled: true, pool: pool);
        PooledResponseMemory firstMemory = firstBuffer.TransferOwnership();

        firstMemory.Dispose();
        firstMemory.Dispose();

        byte[] secondArray = pool.Pool.Rent(1024);
        secondArray[0] = 123;
        var secondBuffer = new PooledResponseBuffer(secondArray, 1024, isPooled: true, pool: pool);
        PooledResponseMemory secondMemory = secondBuffer.TransferOwnership();

        await Assert.That(secondMemory.Memory.Span[0]).IsEqualTo((byte)123);

        secondMemory.Dispose();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TransferredMemory_ConcurrentDisposeReleasesReservationOnce(bool nativeStorage)
    {
        var pool = new ResponseBufferPool(1024 * 1024, managedArraysPerBucket: 1);
        using var release = new ManualResetEventSlim();
        var reservation = new BlockingReservation(release);
        PooledResponseBuffer frame = nativeStorage
            ? new PooledResponseBuffer(pool.RentNative(ResponseBufferPool.NativeMemoryThresholdBytes), 1024)
            : new PooledResponseBuffer(pool.Pool.Rent(1024), 1024, true, pool: pool);
        PooledResponseMemory owner = frame.TransferOwnership(reservation);
        var firstDisposal = Task.Run(owner.Dispose);
        try
        {
            await reservation.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The first disposal is still releasing its reservation and cannot
            // return the owner to the pool until the test opens the barrier.
            owner.Dispose();
            await Assert.That(reservation.Disposals).IsEqualTo(1);
            await Assert.That(() => owner.Memory).Throws<ObjectDisposedException>();
            if (nativeStorage)
            {
                await Assert.That(pool.RetainedNativeBufferCount).IsEqualTo(1);
            }
        }
        finally
        {
            release.Set();
            await firstDisposal.WaitAsync(TimeSpan.FromSeconds(5));
            pool.TrimNativeBuffers();
        }
    }

    private sealed class BlockingReservation(ManualResetEventSlim release) : IResponseMemoryReservation
    {
        private int _disposals;
        public int Disposals => Volatile.Read(ref _disposals);
        public TaskCompletionSource Entered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposals);
            Entered.TrySetResult();
            release.Wait();
        }
    }

    [Test]
    public async Task PooledResponseBuffer_UnpooledBuffer_DoesNotReturnToPool()
    {
        byte[] array = new byte[100];

        // isPooled: false means Dispose is a no-op, no pool reference needed
        var buffer = new PooledResponseBuffer(array, 100, isPooled: false);
        buffer.Dispose(); // Should not throw

        await Assert.That(buffer.IsPooled).IsFalse();
    }

    [Test]
    public async Task PooledResponseBuffer_UnpooledBuffer_NullPoolDoesNotThrow()
    {
        // Unpooled buffers never call Return, so null pool is fine
        byte[] array = new byte[1024];

        var buffer = new PooledResponseBuffer(array, 1024, isPooled: false);
        buffer.Dispose(); // Should not throw — isPooled is false so Return is never called

        await Assert.That(buffer.IsPooled).IsFalse();
    }

    [Test]
    public async Task Create_WithNearMaxIntFetchMaxBytes_DoesNotOverflow()
    {
        // Verify that large fetchMaxBytes values don't cause integer overflow
        var pool = ResponseBufferPool.Create(int.MaxValue - 500_000);

        await Assert.That(pool.MaxArrayLength).IsEqualTo(int.MaxValue);
    }

    [Test]
    public async Task Default_IsSingletonInstance()
    {
        ResponseBufferPool default1 = ResponseBufferPool.Default;
        ResponseBufferPool default2 = ResponseBufferPool.Default;

        await Assert.That(default1).IsSameReferenceAs(default2);
    }

    [Test]
    public async Task Create_DifferentRetentionDepths_UseDifferentSharedPools()
    {
        var shallow = ResponseBufferPool.Create(
            20 * 1024 * 1024,
            managedArraysPerBucket: 4,
            maxRetainedNativeBuffers: 4);
        var consumer = ResponseBufferPool.Create(
            20 * 1024 * 1024,
            managedArraysPerBucket: 16,
            maxRetainedNativeBuffers: 16);
        var nativeShallow = ResponseBufferPool.Create(
            20 * 1024 * 1024,
            managedArraysPerBucket: 16,
            maxRetainedNativeBuffers: 4);

        await Assert.That(shallow).IsNotSameReferenceAs(consumer);
        await Assert.That(nativeShallow).IsNotSameReferenceAs(consumer);
        await Assert.That(shallow.ManagedArraysPerBucket).IsEqualTo(4);
        await Assert.That(consumer.ManagedArraysPerBucket).IsEqualTo(16);
        await Assert.That(nativeShallow.ManagedArraysPerBucket).IsEqualTo(16);
        await Assert.That(nativeShallow.MaxRetainedNativeBuffers).IsEqualTo(4);
        await Assert.That(ResponseBufferPool.Create(20 * 1024 * 1024, 16))
            .IsSameReferenceAs(consumer);
    }
}
