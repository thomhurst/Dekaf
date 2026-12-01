using System.Buffers;
using System.Reflection;
using Dekaf.Protocol.Records;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed class ShareRecordBatchOwnerTests
{
    [Test]
    // Exact zero-allocation assertion depends on the process-wide RecordBatch pool never missing.
    [NotInParallel]
    public async Task WarmOwnerReuse_DoesNotAllocateAcrossManyPolls()
    {
        var pool = new ShareRecordBatchOwner.Pool(new TopicPartition("topic", 0));
        for (int index = 0; index < 64; index++)
        {
            ShareRecordBatchOwner owner = pool.Rent(RecordBatch.RentFromPool());
            owner.Release();
            owner.Release();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 10000; index++)
        {
            ShareRecordBatchOwner owner = pool.Rent(RecordBatch.RentFromPool());
            owner.Release();
            owner.Release();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(pool.Misses).IsEqualTo(1L);
    }

    [Test]
    [Arguments(500, 0, 512)]
    [Arguments(1024, 128, 2048)]
    public async Task MultiplePolls_RetainAllOwnersIncludingRenewedBatches(int batchCount, int renewedCount, int expectedCapacity)
    {
        var pool = new ShareRecordBatchOwner.Pool(new TopicPartition("topic", 0));
        var renewed = new ShareRecordBatchOwner[renewedCount];
        for (int index = 0; index < renewed.Length; index++)
        {
            ShareRecordBatchOwner owner = pool.Rent(RecordBatch.RentFromPool());
            owner.Retain();
            owner.Release();
            owner.Release();
            renewed[index] = owner;
        }

        var owners = new ShareRecordBatchOwner[batchCount];
        try
        {
            for (int poll = 0; poll < 70; poll++)
            {
                for (int index = 0; index < owners.Length; index++)
                {
                    owners[index] = pool.Rent(RecordBatch.RentFromPool());
                }

                foreach (ShareRecordBatchOwner owner in owners)
                {
                    owner.Release();
                    owner.Release();
                }

                Array.Clear(owners);
                await Assert.That(pool.Misses).IsEqualTo((long)batchCount + renewedCount);
                await Assert.That(pool.MaxPoolSize).IsEqualTo(expectedCapacity);
            }
        }
        finally
        {
            foreach (ShareRecordBatchOwner owner in owners)
            {
                if (owner is null)
                {
                    continue;
                }

                owner.Release();
                owner.Release();
            }

            foreach (ShareRecordBatchOwner owner in renewed)
            {
                owner.Release();
            }
        }
    }

    [Test]
    public async Task Reuse_PreservesMetadataAndRejectsStaleOwner()
    {
        var pool = new ShareRecordBatchOwner.Pool(new TopicPartition("topic", 0));
        ShareRecordBatchOwner originalOwner = pool.Rent(RecordBatch.RentFromPool());
        ShareConsumeResult<int, int> original = CreateRecord(short.MinValue);
        original.AttachBatchOwner(originalOwner);
        originalOwner.Release();
        originalOwner.Release();

        ShareRecordBatchOwner owner = pool.Rent(RecordBatch.RentFromPool());
        try
        {
            ShareConsumeResult<int, int> current = CreateRecord(short.MaxValue);
            current.AttachBatchOwner(owner);
            await Assert.That(owner).IsSameReferenceAs(originalOwner);
            await Assert.That(original.Topic).IsEqualTo("topic");
            await Assert.That(original.Partition).IsEqualTo(0);
            await Assert.That(current.Partition).IsEqualTo(0);
            await Assert.That(original.DeliveryCount).IsEqualTo((int)short.MinValue);
            await Assert.That(current.DeliveryCount).IsEqualTo((int)short.MaxValue);
            await Assert.That(current.BatchOwner).IsSameReferenceAs(owner);
            foreach (AcknowledgeType type in Enum.GetValues<AcknowledgeType>())
            {
                current.AcknowledgeType = type;
                await Assert.That(current.AcknowledgeType).IsEqualTo(type);
                await Assert.That(current.BatchOwner).IsSameReferenceAs(owner);
            }

            await Assert.That(() =>
            {
                _ = original.BatchOwner;
            }).Throws<InvalidOperationException>();
        }
        finally
        {
            owner.Release();
            owner.Release();
        }
    }

    [Test]
    public async Task Renewal_KeepsOwnerOutOfPool()
    {
        var pool = new ShareRecordBatchOwner.Pool(new TopicPartition("topic", 0));
        ShareRecordBatchOwner owner = pool.Rent(RecordBatch.RentFromPool());
        owner.Retain();
        owner.Release();
        owner.Release();
        ShareRecordBatchOwner next = pool.Rent(RecordBatch.RentFromPool());
        try
        {
            await Assert.That(next).IsNotSameReferenceAs(owner);
        }
        finally
        {
            owner.Release();
            next.Release();
            next.Release();
        }
    }

    [Test]
    public async Task ExhaustedGeneration_RetiresOwnerInsteadOfWrapping()
    {
        var pool = new ShareRecordBatchOwner.Pool(new TopicPartition("topic", 0));
        ShareRecordBatchOwner first = pool.Rent(RecordBatch.RentFromPool());
        typeof(ShareRecordBatchOwner).GetProperty("Generation",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(first, ShareRecordBatchOwner.MaximumGeneration - 1);
        first.Release();
        first.Release();
        ShareRecordBatchOwner current = pool.Rent(RecordBatch.RentFromPool());
        await Assert.That(current).IsSameReferenceAs(first);
        await Assert.That(current.Generation).IsEqualTo(ShareRecordBatchOwner.MaximumGeneration);
        current.Release();
        current.Release();

        ShareRecordBatchOwner next = pool.Rent(RecordBatch.RentFromPool());
        try
        {
            await Assert.That(next).IsNotSameReferenceAs(first);
            await Assert.That(next.Generation).IsEqualTo(1u);
            await Assert.That(first.Retain).Throws<InvalidOperationException>();
        }
        finally
        {
            next.Release();
            next.Release();
        }
    }

    [Test]
    public async Task ExhaustedPollGeneration_RetainsOneStorageRootAndReturnsPayloadOnce()
    {
        var buffers = new CountingBufferPool();
        byte[] payload = buffers.Rent(32);
        payload[0] = 42;
        var batch = RecordBatch.RentFromPool();
        typeof(RecordBatch).GetField("_pooledRecordData", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(batch, payload);
        typeof(RecordBatch).GetField("_recordDataPool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(batch, buffers);
        var pool = new ShareRecordBatchOwner.Pool(new TopicPartition("topic", 0));
        ShareRecordBatchOwner root = pool.Rent(batch);
        PropertyInfo generation = typeof(ShareRecordBatchOwner).GetProperty("Generation",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        generation.SetValue(root, ShareRecordBatchOwner.MaximumGeneration);
        ShareConsumeResult<int, int> stale = CreateRecord(1);
        stale.AttachBatchOwner(root);
        root.Retain(); // Renewal keeps a separate reference from parser and poll.
        root.ReleasePoll();
        await Assert.That(() =>
        {
            _ = stale.BatchOwner;
        }).Throws<InvalidOperationException>();

        ShareRecordBatchOwner parser = root.RefreshGeneration();
        parser.Retain(); // Next poll takes its own reference.
        parser.CompleteParsing();
        ShareRecordBatchOwner renewal = root.RefreshGeneration();
        await Assert.That(parser.SharesStorageWith(renewal)).IsTrue();
        parser.ReleasePoll();
        await Assert.That(buffers.Returns).IsEqualTo(0);

        // Exhaust replacement tokens too: their storage references must stay flat.
        for (int index = 0; index < 3; index++)
        {
            generation.SetValue(renewal, ShareRecordBatchOwner.MaximumGeneration);
            renewal.Retain();
            renewal.ReleasePoll();
            renewal = renewal.RefreshGeneration();
            object? storage = typeof(ShareRecordBatchOwner).GetField("_batchStorage",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renewal);
            await Assert.That(storage).IsSameReferenceAs(root);
            await Assert.That(payload[0]).IsEqualTo((byte)42);
            await Assert.That(buffers.Returns).IsEqualTo(0);
        }

        ShareRecordBatchOwner unrelated = pool.Rent(RecordBatch.RentFromPool());
        unrelated.CompleteParsing();
        await Assert.That(renewal.SharesStorageWith(unrelated)).IsFalse();
        unrelated.ReleasePoll();
        renewal.Release();
        await Assert.That(buffers.Returns).IsEqualTo(1);
        await Assert.That(root.Retain).Throws<InvalidOperationException>();
    }

    private sealed class CountingBufferPool : ArrayPool<byte>
    {
        internal int Returns
        {
            get; private set;
        }
        public override byte[] Rent(int minimumLength)
        {
            return new byte[minimumLength];
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Returns++;
            Array.Fill(array, (byte)0xff);
        }
    }

    [Test]
    [Arguments(int.MinValue, 1u)]
    [Arguments(-1, (uint)int.MaxValue - 1)]
    [Arguments(int.MaxValue, (uint)int.MaxValue)]
    public async Task GenerationStorage_PreservesFullPartitionAndDeliveryMetadata(int partition, uint generation)
    {
        var pool = new ShareRecordBatchOwner.Pool(new TopicPartition("topic", partition));
        ShareRecordBatchOwner owner = pool.Rent(RecordBatch.RentFromPool());
        typeof(ShareRecordBatchOwner).GetProperty("Generation",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(owner, generation);
        ShareConsumeResult<int, int> record = CreateRecord(int.MaxValue, partition);
        await Assert.That(record.Partition).IsEqualTo(partition);
        record.AttachBatchOwner(owner);
        try
        {
            await Assert.That(record.Partition).IsEqualTo(partition);
            await Assert.That(record.DeliveryCount).IsEqualTo(int.MaxValue);
            await Assert.That(record.BatchOwner).IsSameReferenceAs(owner);
        }
        finally
        {
            owner.Release();
            owner.Release();
        }

        await Assert.That(record.Topic).IsEqualTo("topic");
        await Assert.That(record.Partition).IsEqualTo(partition);
    }

    [Test]
    [Arguments(int.MinValue)]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task CallerCreatedRecord_PreservesFullDeliveryCount(int count)
    {
        ShareConsumeResult<int, int> record = CreateRecord(count);
        await Assert.That(record.DeliveryCount).IsEqualTo(count);
    }

    private static ShareConsumeResult<int, int> CreateRecord(int deliveryCount, int partition = 0)
    {
        return new()
        {
            Topic = "topic",
            Partition = partition,
            Offset = 7,
            Value = 42,
            DeliveryCount = deliveryCount
        };
    }
}
