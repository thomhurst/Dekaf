using System.Buffers;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Internal;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Consumer;

public class PendingFetchDataTests
{
    private static readonly FieldInfo s_activityNameField = typeof(PendingFetchData)
        .GetField("_activityName", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_poolField = typeof(PendingFetchData)
        .GetField("s_pool", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parsedRecordSlabField = typeof(PendingFetchData)
        .GetField("_parsedRecordSlab", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parsedRecordSlabOwnerField = typeof(PendingFetchData)
        .GetField("_parsedRecordSlabOwner", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parsedRecordSlabLengthField = typeof(PendingFetchData)
        .GetField("_parsedRecordSlabLength", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void ClearPool()
    {
        s_poolField.FieldType.GetMethod(nameof(Reservoir.ObjectPool<object>.Clear))!
            .Invoke(s_poolField.GetValue(null), null);
    }

    [Test]
    public async Task Constructor_WithActivityName_UsesCachedValue()
    {
        // Arrange
        const string Topic = "test-topic";
        const string ActivityName = "process test-topic";

        using var pending = PendingFetchData.Create(
            Topic,
            partitionIndex: 0,
            batches: Array.Empty<RecordBatch>(),
            activityName: ActivityName);

        // Assert - uses the provided cached activity name
        await Assert.That(pending.ActivityName).IsEqualTo(ActivityName);
    }

    [Test]
    public async Task Constructor_WithoutActivityName_DefersActivityNameAllocation()
    {
        // Arrange
        const string Topic = "my-topic";

        using var pending = PendingFetchData.Create(
            Topic,
            partitionIndex: 0,
            batches: Array.Empty<RecordBatch>());

        // Assert - no tracing listener has requested the activity name yet.
        await Assert.That(s_activityNameField.GetValue(pending)).IsNull();
    }

    [Test]
    public async Task ActivityName_WithoutProvidedName_GeneratesOnDemand()
    {
        // Arrange
        const string Topic = "my-topic";

        using var pending = PendingFetchData.Create(
            Topic,
            partitionIndex: 0,
            batches: Array.Empty<RecordBatch>());

        // Assert - falls back to lazy activity name creation
        await Assert.That(pending.ActivityName).IsEqualTo("process my-topic");
        await Assert.That(s_activityNameField.GetValue(pending)).IsSameReferenceAs(pending.ActivityName);
    }

    [Test]
    public async Task Constructor_WithActivityName_AvoidsDuplicateAllocation()
    {
        // Arrange - pre-compute the activity name (simulating the cache)
        const string Topic = "shared-topic";
        string activityName = $"process {Topic}";

        using var pending1 = PendingFetchData.Create(
            Topic,
            partitionIndex: 0,
            batches: Array.Empty<RecordBatch>(),
            activityName: activityName);

        using var pending2 = PendingFetchData.Create(
            Topic,
            partitionIndex: 1,
            batches: Array.Empty<RecordBatch>(),
            activityName: activityName);

        // Assert - both instances share the exact same string reference
        await Assert.That(ReferenceEquals(pending1.ActivityName, pending2.ActivityName)).IsTrue();
    }

    [Test]
    public async Task Create_AfterDispose_ReusesPooledInstance()
    {
        // Arrange: create and dispose a PendingFetchData to return it to pool
        var first = PendingFetchData.Create(
            "topic-1",
            partitionIndex: 0,
            batches: Array.Empty<RecordBatch>());
        first.Dispose();

        // Act: create another, which should reuse the pooled instance
        using var second = PendingFetchData.Create(
            "topic-2",
            partitionIndex: 1,
            batches: Array.Empty<RecordBatch>());

        // Assert: the second instance has the correct new state
        await Assert.That(second.Topic).IsEqualTo("topic-2");
        await Assert.That(second.PartitionIndex).IsEqualTo(1);
        await Assert.That(second.LastYieldedOffset).IsEqualTo(-1L);
        await Assert.That(second.TotalBytesConsumed).IsEqualTo(0L);
        await Assert.That(second.MessageCount).IsEqualTo(0L);
    }

    [Test]
    [NotInParallel]
    public async Task RatchetPoolSize_IncreasesMaxPoolSize()
    {
        int before = PendingFetchData.MaxPoolSizeValue;
        int target = before + 100;

        PendingFetchData.RatchetPoolSize(target);

        await Assert.That(PendingFetchData.MaxPoolSizeValue).IsGreaterThanOrEqualTo(target);
        await Assert.That(PendingFetchData.MaxParsedRecordSlabsPerBucketValue)
            .IsGreaterThanOrEqualTo(PoolSizing.ForConsumerParsedRecordSlabs(target));
    }

    [Test]
    [NotInParallel]
    public async Task RatchetPoolSize_PreservesRetainedInstances()
    {
        ClearPool();
        var first = PendingFetchData.Create(
            "topic-1",
            partitionIndex: 0,
            batches: Array.Empty<RecordBatch>());
        first.Dispose();

        PendingFetchData.RatchetPoolSize(PendingFetchData.MaxPoolSizeValue + 1);

        using var second = PendingFetchData.Create(
            "topic-2",
            partitionIndex: 1,
            batches: Array.Empty<RecordBatch>());

        await Assert.That(second).IsSameReferenceAs(first);
    }

    [Test]
    [NotInParallel]
    public async Task RatchetPoolSize_DoesNotDecrease()
    {
        // Ratchet to a known high value first to avoid ordering dependency with other tests
        PendingFetchData.RatchetPoolSize(PendingFetchData.MaxPoolSizeValue + 100);
        int current = PendingFetchData.MaxPoolSizeValue;

        // Try to ratchet down — should be no-op
        PendingFetchData.RatchetPoolSize(1);
        await Assert.That(PendingFetchData.MaxPoolSizeValue).IsGreaterThanOrEqualTo(current);
    }

    [Test]
    public async Task Create_WithAbortedTransactions_ReusesClearedDictionary()
    {
        // Arrange: first instance has aborted transactions, dispose returns to pool
        Dekaf.Protocol.Messages.AbortedTransaction[] abortedTxns = new[] { new Dekaf.Protocol.Messages.AbortedTransaction { ProducerId = 1, FirstOffset = 10 } };
        var first = PendingFetchData.Create(
            "topic",
            partitionIndex: 0,
            batches: Array.Empty<RecordBatch>(),
            abortedTransactions: abortedTxns);
        first.Dispose();

        // Act: second instance without aborted transactions (reuses pooled dictionary, now empty)
        using var second = PendingFetchData.Create(
            "topic",
            partitionIndex: 0,
            batches: Array.Empty<RecordBatch>());

        // Assert: instance is usable and has correct state
        await Assert.That(second.Topic).IsEqualTo("topic");
        await Assert.That(second.LastYieldedOffset).IsEqualTo(-1L);
    }

    [Test]
    [NotInParallel]
    public async Task Dispose_ReleasesParsedRecordSlabBeforePooledReuse()
    {
        ClearPool();
        var first = PendingFetchData.Create("topic-1", 0, Array.Empty<RecordBatch>());
        var slabPool = new RecordingSlabPool();
        var slab = new Record[32];
        slab[^1] = new Record { Value = new byte[] { 42 } };
        s_parsedRecordSlabField.SetValue(first, slab);
        s_parsedRecordSlabOwnerField.SetValue(first, slabPool);
        s_parsedRecordSlabLengthField.SetValue(first, slab.Length);
        first.Dispose();

        using var second = PendingFetchData.Create("topic-2", 1, Array.Empty<RecordBatch>());

        await Assert.That(second).IsSameReferenceAs(first);
        await Assert.That(s_parsedRecordSlabField.GetValue(second)).IsNull();
        await Assert.That(s_parsedRecordSlabOwnerField.GetValue(second)).IsNull();
        await Assert.That(s_parsedRecordSlabLengthField.GetValue(second)).IsEqualTo(0);
        // The owner scrubs the used range itself and returns to the pool it rented from,
        // without paying for the pool's whole-array clear.
        await Assert.That(slabPool.Returned).IsSameReferenceAs(slab);
        await Assert.That(slabPool.ReturnedWithClear).IsFalse();
        await Assert.That(slab[^1]).IsEqualTo(default(Record));
    }

    private sealed class RecordingSlabPool : ArrayPool<Record>
    {
        public Record[]? Returned
        {
            get; private set;
        }
        public bool? ReturnedWithClear
        {
            get; private set;
        }

        public override Record[] Rent(int minimumLength)
        {
            return new Record[minimumLength];
        }

        public override void Return(Record[] array, bool clearArray = false)
        {
            Returned = array;
            ReturnedWithClear = clearArray;
        }
    }
}
