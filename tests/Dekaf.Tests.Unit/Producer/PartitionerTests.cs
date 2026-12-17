using System.Reflection;
using System.Text;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

internal static class StickyPartitionerTestHelpers
{
    public static void SetCounter(object partitioner, uint value)
    {
        FieldInfo trackerField = partitioner.GetType().GetField("_stickyPartitionTracker",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(partitioner.GetType().Name, "_stickyPartitionTracker");

        object tracker = trackerField.GetValue(partitioner)
            ?? throw new InvalidOperationException("_stickyPartitionTracker was null.");

        FieldInfo counterField = tracker.GetType().GetField("_counter",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(tracker.GetType().Name, "_counter");

        if (counterField.FieldType == typeof(int))
        {
            counterField.SetValue(tracker, unchecked((int)value));
            return;
        }

        counterField.SetValue(tracker, value);
    }
}

public class DefaultPartitionerTests
{
    private const string Topic = "test-topic";

    [Test]
    [Arguments(0, 0, "stickyBatchSize")]
    [Arguments(-1, 0, "stickyBatchSize")]
    [Arguments(1, -1, "availabilityTimeoutMs")]
    public async Task Constructor_InvalidBoundary_ThrowsForParameter(
        int stickyBatchSize, int availabilityTimeoutMs, string parameterName)
    {
        await Assert.That(() => new DefaultPartitioner(stickyBatchSize, availabilityTimeoutMs: availabilityTimeoutMs))
            .Throws<ArgumentOutOfRangeException>().WithParameterName(parameterName);
    }

    [Test]
    public async Task Constructor_OneByteBatchAndZeroTimeout_Succeeds()
    {
        await Assert.That(() => new DefaultPartitioner(stickyBatchSize: 1, availabilityTimeoutMs: 0))
            .ThrowsNothing();
    }

    [Test]
    public async Task BuiltInPartitioners_PreserveLegacyConstructorSignatures()
    {
        Type[] parameterTypes = new[] { typeof(int), typeof(bool), typeof(int), typeof(bool) };

        await Assert.That(typeof(DefaultPartitioner).GetConstructor(parameterTypes)).IsNotNull();
        await Assert.That(typeof(StickyPartitioner).GetConstructor(parameterTypes)).IsNotNull();
    }

    [Test]
    public async Task Partition_WithNullKey_ReturnsValidPartition()
    {
        var partitioner = new DefaultPartitioner();
        int partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);

        await Assert.That(partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition).IsLessThan(5);
    }

    [Test]
    public async Task Partition_WithNullKey_SticksToSamePartition()
    {
        var partitioner = new DefaultPartitioner();

        int partition1 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);
        int partition2 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);
        int partition3 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);

        await Assert.That(partition1).IsEqualTo(partition2);
        await Assert.That(partition2).IsEqualTo(partition3);
    }

    [Test]
    public async Task Partition_HashesOnlyNonNullEmptyKeysOnOptedInTopics()
    {
        const string RepartitionTopic = "internal-repartition";
        var partitioner = new DefaultPartitioner { HashEmptyKeysForTopic = static topic => topic == RepartitionTopic };
        var sticky = (IUniformStickyPartitioner)partitioner;
        int expected = Murmur2.Partition([], 7);

        partitioner.OnBatchComplete(RepartitionTopic, 7);
        await Assert.That(partitioner.Partition(RepartitionTopic, [], keyIsNull: false, 7)).IsEqualTo(expected);
        await Assert.That(sticky.UsesStickyPartition(RepartitionTopic, [], keyIsNull: false)).IsFalse();
        await Assert.That(sticky.UsesStickyPartition(RepartitionTopic, [], keyIsNull: true)).IsTrue();
        await Assert.That(sticky.UsesStickyPartition(Topic, [], keyIsNull: false)).IsTrue();
    }

    [Test]
    public async Task Partition_ReusesRepartitionTopicMembershipAcrossPartitionCountChanges()
    {
        const string RepartitionTopic = "internal-repartition";
        int lookups = 0;
        var partitioner = new DefaultPartitioner
        {
            HashEmptyKeysForTopic = topic =>
            {
                lookups++;
                return topic == RepartitionTopic;
            }
        };
        var sticky = (IUniformStickyPartitioner)partitioner;

        foreach (int count in new[] { 3, 7, 12 })
        {
            await Assert.That(partitioner.Partition(RepartitionTopic, [], keyIsNull: false, count))
                .IsEqualTo(Murmur2.Partition([], count));
            await Assert.That(sticky.UsesStickyPartition(RepartitionTopic, [], keyIsNull: false)).IsFalse();
        }

        await Assert.That(lookups).IsEqualTo(1);
        await Assert.That(sticky.UsesStickyPartition(Topic, [], keyIsNull: false)).IsTrue();
    }

    [Test]
    public async Task OnBatchComplete_ChangesPartition()
    {
        var partitioner = new DefaultPartitioner();
        const int PartitionCount = 5;

        int partition1 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        partitioner.OnBatchComplete("test-topic", PartitionCount);
        int partition2 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);

        await Assert.That(partition1).IsNotEqualTo(partition2);
    }

    [Test]
    public async Task Partition_WithKey_UsesHashPartitioning()
    {
        var partitioner = new DefaultPartitioner();
        ReadOnlySpan<byte> key = "test-key"u8;

        int partition1 = partitioner.Partition("test-topic", key, false, 5);
        int partition2 = partitioner.Partition("test-topic", key, false, 5);

        // Same key should always map to same partition
        await Assert.That(partition1).IsEqualTo(partition2);
        await Assert.That(partition1).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition1).IsLessThan(5);
    }

    [Test]
    public async Task OnRecordAppended_WhenBatchSizeReached_SwitchesPartition()
    {
        var partitioner = new DefaultPartitioner(stickyBatchSize: 10);
        var uniformStickyPartitioner = (IUniformStickyPartitioner)partitioner;
        const int PartitionCount = 5;

        int partition1 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        uniformStickyPartitioner.OnRecordAppended("test-topic", partition1, bytes: 4, PartitionCount);
        int stillSticky = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);

        uniformStickyPartitioner.OnRecordAppended("test-topic", partition1, bytes: 6, PartitionCount);
        int partition2 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);

        await Assert.That(stillSticky).IsEqualTo(partition1);
        await Assert.That(partition2).IsNotEqualTo(partition1);
    }

    [Test]
    public async Task OnRecordAppended_AfterRotation_IgnoresRecordsForThePreviousPartition()
    {
        var partitioner = new DefaultPartitioner(stickyBatchSize: 10);
        var uniform = (IUniformStickyPartitioner)partitioner;
        const int PartitionCount = 5;

        int partition1 = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount);
        uniform.OnRecordAppended(Topic, partition1, bytes: 10, PartitionCount);
        int partition2 = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount);

        // A record resolved before the rotation must not count toward the new partition.
        uniform.OnRecordAppended(Topic, partition1, bytes: 10, PartitionCount);
        uniform.OnRecordAppended(Topic, partition2, bytes: 9, PartitionCount);
        int stillSticky = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount);
        uniform.OnRecordAppended(Topic, partition2, bytes: 1, PartitionCount);
        int partition3 = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount);

        await Assert.That(partition2).IsNotEqualTo(partition1);
        await Assert.That(stillSticky).IsEqualTo(partition2);
        await Assert.That(partition3).IsNotEqualTo(partition2);
    }

    [Test]
    public async Task OnRecordAppended_AfterAnotherPartitionerAssignsOnTheSameThread_UpdatesOnlyItsOwnState()
    {
        var first = new DefaultPartitioner(stickyBatchSize: 10);
        var second = new DefaultPartitioner(stickyBatchSize: 10);
        const int PartitionCount = 5;

        int secondPartition = second.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount);
        int firstPartition = first.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount);

        // The first partitioner assigned last on this thread; the append belongs to the second.
        ((IUniformStickyPartitioner)second).OnRecordAppended(Topic, secondPartition, bytes: 10, PartitionCount);

        await Assert.That(first.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount)).IsEqualTo(firstPartition);
        await Assert.That(second.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount)).IsNotEqualTo(secondPartition);
    }

    [Test]
    public async Task OnRecordAppended_WithEqualTopicFromAnotherStringInstance_CountsTowardTheSameState()
    {
        var partitioner = new DefaultPartitioner(stickyBatchSize: 10);
        var uniform = (IUniformStickyPartitioner)partitioner;
        const int PartitionCount = 5;
        string copy = new(Topic.AsSpan());

        int partition1 = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount);
        int copyPartition = partitioner.Partition(copy, ReadOnlySpan<byte>.Empty, true, PartitionCount);
        uniform.OnRecordAppended(copy, partition1, bytes: 5, PartitionCount);
        uniform.OnRecordAppended(Topic, partition1, bytes: 5, PartitionCount);
        int partition2 = partitioner.Partition(copy, ReadOnlySpan<byte>.Empty, true, PartitionCount);

        await Assert.That(ReferenceEquals(copy, Topic)).IsFalse();
        await Assert.That(copyPartition).IsEqualTo(partition1);
        await Assert.That(partition2).IsNotEqualTo(partition1);
    }

    [Test]
    [Arguments(true, "", true)]
    [Arguments(false, "", true)]
    [Arguments(false, "key", false)]
    public async Task UniformPartition_ReportsStickyDecisionAndMatchesPublicPartition(
        bool keyIsNull,
        string keyText,
        bool expectedSticky)
    {
        IUniformStickyPartitioner[] partitioners = [new DefaultPartitioner(), new StickyPartitioner()];
        byte[] key = Encoding.UTF8.GetBytes(keyText);
        foreach (IUniformStickyPartitioner uniform in partitioners)
        {
            foreach (int partitionCount in new[] { 1, 5 })
            {
                int resolved = uniform.Partition(Topic, key, keyIsNull, partitionCount, out bool usesStickyPartition);
                int expected = ((IPartitioner)uniform).Partition(Topic, key, keyIsNull, partitionCount);

                await Assert.That(usesStickyPartition).IsEqualTo(expectedSticky);
                await Assert.That(resolved).IsEqualTo(expected);
            }
        }
    }

    [Test]
    public async Task OnRecordAppended_FromConcurrentThreads_RotatesAndKeepsAValidPartition()
    {
        var partitioner = new DefaultPartitioner(stickyBatchSize: 1_000);
        var uniform = (IUniformStickyPartitioner)partitioner;
        const int PartitionCount = 7;
        const int Threads = 8;
        const int RecordsPerThread = 10_000;
        int[] partitionsSeen = new int[PartitionCount];
        using var start = new Barrier(Threads);

        var workers = new Task[Threads];
        for (int t = 0; t < Threads; t++)
        {
            workers[t] = Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                for (int i = 0; i < RecordsPerThread; i++)
                {
                    int partition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, true, PartitionCount);
                    Interlocked.Increment(ref partitionsSeen[partition]);
                    uniform.OnRecordAppended(Topic, partition, bytes: 10, PartitionCount);
                }
            }, TaskCreationOptions.LongRunning);
        }

        await Task.WhenAll(workers);

        // 800 KB in 1 KB sticky batches spreads records over every partition.
        await Assert.That(partitionsSeen.Count(static count => count > 0)).IsEqualTo(PartitionCount);
        await Assert.That(partitionsSeen.Sum()).IsEqualTo(Threads * RecordsPerThread);
    }

    [Test]
    public async Task Partition_WhenIgnoreKeysTrue_UsesStickyPartitionForKeyedMessages()
    {
        var partitioner = new DefaultPartitioner(stickyBatchSize: 1024, ignoreKeys: true);

        int partition1 = partitioner.Partition("test-topic", "key-1"u8, false, 5);
        int partition2 = partitioner.Partition("test-topic", "key-2"u8, false, 5);

        await Assert.That(partition2).IsEqualTo(partition1);
    }

    [Test]
    public async Task AdaptivePartitioning_WithAvailabilityTimeout_SkipsBackedUpPartition()
    {
        var partitioner = new DefaultPartitioner(
            stickyBatchSize: 1,
            adaptivePartitioning: true,
            availabilityTimeoutMs: 1);
        var uniformStickyPartitioner = (IUniformStickyPartitioner)partitioner;
        const int PartitionCount = 3;

        StickyPartitionerTestHelpers.SetCounter(partitioner, uint.MaxValue);
        int partition1 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        uniformStickyPartitioner.SetPartitionQueueByteProvider(
            (_, partition) => partition == partition1 ? 1024 : 0);

        Thread.Sleep(5);
        uniformStickyPartitioner.OnRecordAppended("test-topic", partition1, bytes: 1, PartitionCount);
        int partition2 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);

        await Assert.That(partition2).IsNotEqualTo(partition1);
    }

    [Test]
    public async Task RackAwarePartitioning_SelectsOnlyLocalLeaders()
    {
        DefaultPartitioner partitioner = CreateRackAwarePartitioner(stickyBatchSize: 1);
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetRackLocalPartitionsProvider(static (_, _, _) => [0, 2]);

        var selected = new HashSet<int>();
        for (int i = 0; i < 20; i++)
        {
            int partition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 4);
            selected.Add(partition);
            uniform.OnRecordAppended(Topic, partition, bytes: 1, partitionCount: 4);
        }

        await Assert.That(selected).Contains(0);
        await Assert.That(selected).Contains(2);
        await Assert.That(selected).Count().IsEqualTo(2);
    }

    [Test]
    public async Task RackAwarePartitioning_UnevenLocalLeadersRotateUniformly()
    {
        DefaultPartitioner partitioner = CreateRackAwarePartitioner(stickyBatchSize: 1);
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetRackLocalPartitionsProvider(static (_, _, _) => [0, 9]);
        int[] selections = new int[10];

        for (int i = 0; i < 100; i++)
        {
            int partition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 10);
            selections[partition]++;
            uniform.OnRecordAppended(Topic, partition, bytes: 1, partitionCount: 10);
        }

        await Assert.That(selections[0]).IsEqualTo(50);
        await Assert.That(selections[9]).IsEqualTo(50);
    }

    [Test]
    public async Task RackAwarePartitioning_StaleRackSnapshotFallsBackSafely()
    {
        DefaultPartitioner partitioner = CreateRackAwarePartitioner(
            stickyBatchSize: 1,
            adaptivePartitioning: true);
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetRackLocalPartitionsProvider(static (_, _, partitionCount) =>
            partitionCount == 3 ? [0, 2] : []);
        uniform.SetPartitionQueueByteProvider(static (_, _) => 0);

        int partition = partitioner.Partition(
            Topic,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            partitionCount: 2);

        await Assert.That(partition).IsIn(0, 1);
    }

    [Test]
    public async Task RackAwarePartitioning_PreservesKeyHashing()
    {
        DefaultPartitioner partitioner = CreateRackAwarePartitioner();
        ((IUniformStickyPartitioner)partitioner).SetRackLocalPartitionsProvider(static (_, _, _) => [0]);
        ReadOnlySpan<byte> key = "keyed-record"u8;

        int partition = partitioner.Partition(Topic, key, keyIsNull: false, partitionCount: 4);

        await Assert.That(partition).IsEqualTo(Murmur2.Partition(key, 4));
    }

    [Test]
    public async Task RackAwarePartitioning_WhenIgnoreKeys_SelectsLocalLeader()
    {
        DefaultPartitioner partitioner = CreateRackAwarePartitioner(ignoreKeys: true);
        ((IUniformStickyPartitioner)partitioner).SetRackLocalPartitionsProvider(static (_, _, _) => [2]);

        int partition = partitioner.Partition(Topic, "keyed-record"u8, keyIsNull: false, partitionCount: 4);

        await Assert.That(partition).IsEqualTo(2);
    }

    [Test]
    public async Task RackAwarePartitioning_WithoutLocalMetadata_FallsBackToAllPartitions()
    {
        DefaultPartitioner partitioner = CreateRackAwarePartitioner(stickyBatchSize: 1);
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetRackLocalPartitionsProvider(static (_, _, _) => []);
        StickyPartitionerTestHelpers.SetCounter(partitioner, uint.MaxValue);

        var selected = new HashSet<int>();
        for (int i = 0; i < 3; i++)
        {
            int partition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 3);
            selected.Add(partition);
            uniform.OnRecordAppended(Topic, partition, bytes: 1, partitionCount: 3);
        }

        await Assert.That(selected).Count().IsEqualTo(3);
    }

    [Test]
    public async Task RackAwarePartitioning_WhenLocalLeaderUnavailable_FallsBackGlobally()
    {
        DefaultPartitioner partitioner = CreateRackAwarePartitioner(
            stickyBatchSize: 1,
            adaptivePartitioning: true,
            availabilityTimeoutMs: 1);
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetRackLocalPartitionsProvider(static (_, _, _) => [0]);
        bool localLeaderBackedUp = false;
        uniform.SetPartitionQueueByteProvider(
            (_, partition) => partition == 0 && localLeaderBackedUp ? 1024 : 0);

        int initial = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 3);
        await Assert.That(initial).IsEqualTo(0);
        localLeaderBackedUp = true;
        uniform.OnRecordAppended(Topic, initial, bytes: 1, partitionCount: 3);
        Thread.Sleep(5);
        uniform.OnRecordAppended(Topic, initial, bytes: 1, partitionCount: 3);

        int fallback = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 3);

        await Assert.That(fallback).IsNotEqualTo(0);
    }

    [Test]
    public async Task RackAwarePartitioning_LeaderRackChangeUpdatesEligiblePartition()
    {
        string[] racks = new[] { "rack-a", "rack-b" };
        DefaultPartitioner partitioner = CreateRackAwarePartitioner(stickyBatchSize: 1);
        var uniform = (IUniformStickyPartitioner)partitioner;
        int[] initialLocalPartitions = new[] { 0 };
        int[] updatedLocalPartitions = new[] { 1 };
        uniform.SetRackLocalPartitionsProvider(
            (_, _, _) => racks[0] == "rack-a" ? initialLocalPartitions : updatedLocalPartitions);

        int initial = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 2);
        await Assert.That(initial).IsEqualTo(0);
        racks[0] = "rack-b";
        racks[1] = "rack-a";
        uniform.OnRecordAppended(Topic, initial, bytes: 1, partitionCount: 2);

        int updated = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 2);

        await Assert.That(updated).IsEqualTo(1);
    }

    [Test]
    public async Task RackAwarePartitioning_WhenDisabled_DoesNotFilterPartitions()
    {
        var partitioner = new DefaultPartitioner(
            stickyBatchSize: 1,
            adaptivePartitioning: false,
            availabilityTimeoutMs: 0,
            ignoreKeys: false,
            rackAwarePartitioning: false,
            clientRack: "rack-a");
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetRackLocalPartitionsProvider(static (_, _, _) => [0]);
        StickyPartitionerTestHelpers.SetCounter(partitioner, uint.MaxValue);

        int first = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 3);
        uniform.OnRecordAppended(Topic, first, bytes: 1, partitionCount: 3);
        int second = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 3);

        await Assert.That(first).IsEqualTo(0);
        await Assert.That(second).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StickySwitch_NeverSelectsLeaderlessPartition(bool rackAwarePartitioning)
    {
        var partitioner = new DefaultPartitioner(
            stickyBatchSize: 1,
            adaptivePartitioning: false,
            availabilityTimeoutMs: 0,
            ignoreKeys: false,
            rackAwarePartitioning,
            clientRack: "rack-a");
        var uniform = (IUniformStickyPartitioner)partitioner;
        // No leader in the client rack, so rack-aware selection falls back to the global set.
        uniform.SetRackLocalPartitionsProvider(static (_, _, _) => []);
        uniform.SetAvailablePartitionsProvider(static (_, _) => [1, 3]);

        var selected = new HashSet<int>();
        for (int i = 0; i < 20; i++)
        {
            int partition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 5);
            selected.Add(partition);
            uniform.OnRecordAppended(Topic, partition, bytes: 1, partitionCount: 5);
        }

        await Assert.That(selected).IsEquivalentTo([1, 3]);
    }

    [Test]
    [Arguments(0L)]
    [Arguments(4096L)]
    public async Task StickySwitch_Adaptive_NeverSelectsLeaderlessPartition(long queuedBytesOnLeaders)
    {
        // With queued bytes on the leaders, the empty leaderless partitions would win the
        // adaptive weighting if they were candidates.
        var partitioner = new DefaultPartitioner(stickyBatchSize: 1, adaptivePartitioning: true);
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetPartitionQueueByteProvider((_, partition) => partition is 0 or 2 ? queuedBytesOnLeaders : 0);
        uniform.SetAvailablePartitionsProvider(static (_, _) => [0, 2]);

        var selected = new HashSet<int>();
        for (int i = 0; i < 20; i++)
        {
            int partition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 4);
            selected.Add(partition);
            uniform.OnRecordAppended(Topic, partition, bytes: 1, partitionCount: 4);
        }

        await Assert.That(selected).IsEquivalentTo([0, 2]);
    }

    [Test]
    public async Task StickySwitch_SingleLeaderPartition_StaysOnIt()
    {
        var partitioner = new StickyPartitioner(stickyBatchSize: 1);
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetAvailablePartitionsProvider(static (_, _) => [2]);

        var selected = new HashSet<int>();
        for (int i = 0; i < 5; i++)
        {
            int partition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 3);
            selected.Add(partition);
            uniform.OnRecordAppended(Topic, partition, bytes: 1, partitionCount: 3);
        }

        await Assert.That(selected).IsEquivalentTo([2]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitialAdaptiveSelection_WeightsAboveInt32MaxValue_ReachesEveryHealthyPartition(bool rackLocal)
    {
        // 99 empty partitions weigh 32 MiB + 1 each, so the total weight is 3,321,888,868 and
        // partitions 64-98 start above Int32.MaxValue in the cumulative distribution.
        const int PartitionCount = 100;
        const int BackedUpPartition = 99;
        int[] allPartitions = Enumerable.Range(0, PartitionCount).ToArray();
        DefaultPartitioner partitioner = rackLocal
            ? CreateRackAwarePartitioner(adaptivePartitioning: true)
            : new DefaultPartitioner(adaptivePartitioning: true);
        var uniform = (IUniformStickyPartitioner)partitioner;
        uniform.SetPartitionQueueByteProvider(
            static (_, partition) => partition == BackedUpPartition ? 32L * 1024 * 1024 : 0);
        if (rackLocal)
        {
            uniform.SetRackLocalPartitionsProvider((_, _, _) => allPartitions);
        }

        // Each new topic makes one initial weighted choice; one partitioner keeps one random stream.
        // Every healthy partition carries ~1% of the weight, so 4,000 draws miss one with
        // probability below 1e-15.
        var selected = new HashSet<int>();
        for (int i = 0; i < 4_000; i++)
        {
            selected.Add(partitioner.Partition($"topic-{i}", ReadOnlySpan<byte>.Empty, keyIsNull: true, PartitionCount));
        }

        await Assert.That(selected.Count(static partition => partition >= 64 && partition < BackedUpPartition)).IsEqualTo(35);
    }

    [Test]
    public async Task RandomPartitionSelector_NextUInt64_ProducesValuesAboveUInt32Range()
    {
        var selector = new RandomPartitionSelector();
        bool sawHighBits = false;
        for (int i = 0; i < 64 && !sawHighBits; i++)
        {
            sawHighBits = selector.NextUInt64() > uint.MaxValue;
        }

        await Assert.That(sawHighBits).IsTrue();
    }

    private static DefaultPartitioner CreateRackAwarePartitioner(
        int stickyBatchSize = int.MaxValue,
        bool adaptivePartitioning = false,
        int availabilityTimeoutMs = 0,
        bool ignoreKeys = false)
    {
        return new(
            stickyBatchSize,
            adaptivePartitioning,
            availabilityTimeoutMs,
            ignoreKeys,
            rackAwarePartitioning: true,
            clientRack: "rack-a");
    }

    [Test]
    public async Task Partition_NearUIntMaxValue_NeverReturnsNegative()
    {
        var partitioner = new DefaultPartitioner();
        StickyPartitionerTestHelpers.SetCounter(partitioner, uint.MaxValue - 100);

        // Call partition and OnBatchComplete many times around the overflow point
        for (int i = 0; i < 200; i++)
        {
            string topicName = $"test-topic-{i}";
            int partition = partitioner.Partition(topicName, ReadOnlySpan<byte>.Empty, true, 7);
            await Assert.That(partition).IsGreaterThanOrEqualTo(0);
            await Assert.That(partition).IsLessThan(7);

            partitioner.OnBatchComplete(topicName, 7);
        }
    }

    [Test]
    public async Task Partition_AtUIntMaxValue_HandlesOverflowCorrectly()
    {
        var partitioner = new DefaultPartitioner();
        const int PartitionCount = 10;

        StickyPartitionerTestHelpers.SetCounter(partitioner, uint.MaxValue - 1);

        partitioner.OnBatchComplete("test-topic", PartitionCount);
        int partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        await Assert.That(partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition).IsLessThan(PartitionCount);

        partitioner.OnBatchComplete("test-topic", PartitionCount);
        partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        await Assert.That(partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition).IsLessThan(PartitionCount);
    }

    [Test]
    public async Task Partition_ConcurrentTopics_PreserveIndependentStickyState()
    {
        var partitioner = new DefaultPartitioner();
        var uniform = (IUniformStickyPartitioner)partitioner;
        const string FirstTopic = "first-topic";
        const string SecondTopic = "second-topic";
        const int PartitionCount = 17;

        int firstPartition = partitioner.Partition(
            FirstTopic,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            PartitionCount);
        int secondPartition = partitioner.Partition(
            SecondTopic,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            PartitionCount);
        while (secondPartition == firstPartition)
        {
            partitioner.OnBatchComplete(SecondTopic, PartitionCount);
            secondPartition = partitioner.Partition(
                SecondTopic,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                PartitionCount);
        }

        int statePreserved = 1;
        var tasks = new Task[8];
        for (int taskIndex = 0; taskIndex < tasks.Length; taskIndex++)
        {
            tasks[taskIndex] = Task.Run(() =>
            {
                for (int i = 0; i < 10_000; i++)
                {
                    string topic = (i & 1) == 0 ? FirstTopic : SecondTopic;
                    int expected = (i & 1) == 0 ? firstPartition : secondPartition;
                    int actual = partitioner.Partition(
                        topic,
                        ReadOnlySpan<byte>.Empty,
                        keyIsNull: true,
                        PartitionCount);
                    if (actual != expected)
                    {
                        Interlocked.Exchange(ref statePreserved, 0);
                    }

                    uniform.OnRecordAppended(topic, actual, bytes: 1, PartitionCount);
                }
            });
        }

        await Task.WhenAll(tasks);
        await Assert.That(statePreserved).IsEqualTo(1);
    }
}

public class StickyPartitionerTests
{
    [Test]
    [Arguments(0, 0, "stickyBatchSize")]
    [Arguments(-1, 0, "stickyBatchSize")]
    [Arguments(1, -1, "availabilityTimeoutMs")]
    public async Task Constructor_InvalidBoundary_ThrowsForParameter(
        int stickyBatchSize, int availabilityTimeoutMs, string parameterName)
    {
        await Assert.That(() => new StickyPartitioner(stickyBatchSize, availabilityTimeoutMs: availabilityTimeoutMs))
            .Throws<ArgumentOutOfRangeException>().WithParameterName(parameterName);
    }

    [Test]
    public async Task Constructor_OneByteBatchAndZeroTimeout_Succeeds()
    {
        await Assert.That(() => new StickyPartitioner(stickyBatchSize: 1, availabilityTimeoutMs: 0))
            .ThrowsNothing();
    }

    [Test]
    public async Task RackAwarePartitioning_SelectsLocalLeader()
    {
        const string Topic = "test-topic";
        var partitioner = new StickyPartitioner(
            stickyBatchSize: int.MaxValue,
            adaptivePartitioning: false,
            availabilityTimeoutMs: 0,
            ignoreKeys: false,
            rackAwarePartitioning: true,
            clientRack: "rack-a");
        ((IUniformStickyPartitioner)partitioner).SetRackLocalPartitionsProvider(static (_, _, _) => [1]);

        int partition = partitioner.Partition(Topic, ReadOnlySpan<byte>.Empty, keyIsNull: true, partitionCount: 3);

        await Assert.That(partition).IsEqualTo(1);
    }

    [Test]
    public async Task Partition_WithNullKey_ReturnsValidPartition()
    {
        var partitioner = new StickyPartitioner();
        int partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);

        await Assert.That(partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition).IsLessThan(5);
    }

    [Test]
    public async Task Partition_WithNullKey_SticksToSamePartition()
    {
        var partitioner = new StickyPartitioner();

        int partition1 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);
        int partition2 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);
        int partition3 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);

        await Assert.That(partition1).IsEqualTo(partition2);
        await Assert.That(partition2).IsEqualTo(partition3);
    }

    [Test]
    public async Task OnBatchComplete_ChangesPartition()
    {
        var partitioner = new StickyPartitioner();
        const int PartitionCount = 5;

        int partition1 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        partitioner.OnBatchComplete("test-topic", PartitionCount);
        int partition2 = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);

        // Should have switched to a different partition
        await Assert.That(partition1).IsNotEqualTo(partition2);
    }

    [Test]
    public async Task Partition_DifferentTopics_UsesDifferentPartitions()
    {
        var partitioner = new StickyPartitioner();

        int partition1 = partitioner.Partition("topic-a", ReadOnlySpan<byte>.Empty, true, 5);
        int partition2 = partitioner.Partition("topic-b", ReadOnlySpan<byte>.Empty, true, 5);

        // Different topics should be tracked independently
        // (might be same partition by chance, but should be tracked separately)
        int sameAgain1 = partitioner.Partition("topic-a", ReadOnlySpan<byte>.Empty, true, 5);
        int sameAgain2 = partitioner.Partition("topic-b", ReadOnlySpan<byte>.Empty, true, 5);

        await Assert.That(partition1).IsEqualTo(sameAgain1);
        await Assert.That(partition2).IsEqualTo(sameAgain2);
    }

    [Test]
    public async Task Partition_WithKey_UsesHashPartitioning()
    {
        var partitioner = new StickyPartitioner();
        ReadOnlySpan<byte> key = "test-key"u8;

        int partition1 = partitioner.Partition("test-topic", key, false, 5);
        int partition2 = partitioner.Partition("test-topic", key, false, 5);

        // Same key should always map to same partition
        await Assert.That(partition1).IsEqualTo(partition2);
        await Assert.That(partition1).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition1).IsLessThan(5);
    }

    [Test]
    public async Task Partition_NearUIntMaxValue_NeverReturnsNegative()
    {
        var partitioner = new StickyPartitioner();
        StickyPartitionerTestHelpers.SetCounter(partitioner, uint.MaxValue - 100);

        // Call partition and OnBatchComplete many times around the overflow point
        for (int i = 0; i < 200; i++)
        {
            string topicName = $"test-topic-{i}";
            int partition = partitioner.Partition(topicName, ReadOnlySpan<byte>.Empty, true, 7);
            await Assert.That(partition).IsGreaterThanOrEqualTo(0);
            await Assert.That(partition).IsLessThan(7);

            partitioner.OnBatchComplete(topicName, 7);
        }
    }

    [Test]
    public async Task OnBatchComplete_AtUIntMaxValue_HandlesOverflowCorrectly()
    {
        var partitioner = new StickyPartitioner();
        const int PartitionCount = 10;

        StickyPartitionerTestHelpers.SetCounter(partitioner, uint.MaxValue - 1);

        // Trigger overflow with OnBatchComplete
        partitioner.OnBatchComplete("test-topic", PartitionCount);
        int partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);

        await Assert.That(partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition).IsLessThan(PartitionCount);

        // Trigger another overflow
        partitioner.OnBatchComplete("test-topic", PartitionCount);
        partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);

        await Assert.That(partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition).IsLessThan(PartitionCount);
    }
}

public class RoundRobinPartitionerTests
{
    [Test]
    public async Task Partition_ReturnsValidPartition()
    {
        var partitioner = new RoundRobinPartitioner();
        int partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 5);

        await Assert.That(partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition).IsLessThan(5);
    }

    [Test]
    public async Task Partition_RoundRobins()
    {
        var partitioner = new RoundRobinPartitioner();
        var partitions = new HashSet<int>();

        // Call enough times to cycle through all partitions
        for (int i = 0; i < 10; i++)
        {
            int partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 3);
            partitions.Add(partition);
        }

        await Assert.That(partitions.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Partition_IgnoresKey()
    {
        var partitioner = new RoundRobinPartitioner();
        ReadOnlySpan<byte> key = "test-key"u8;

        var partitions = new HashSet<int>();

        // Even with a key, it should round-robin
        for (int i = 0; i < 10; i++)
        {
            int partition = partitioner.Partition("test-topic", key, false, 3);
            partitions.Add(partition);
        }

        // Should cycle through all partitions despite having the same key
        await Assert.That(partitions.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Partition_NearUIntMaxValue_NeverReturnsNegative()
    {
        var partitioner = new RoundRobinPartitioner();

        // Set counter to near uint.MaxValue using reflection
        FieldInfo? counterField = typeof(RoundRobinPartitioner).GetField("_counter",
            BindingFlags.NonPublic | BindingFlags.Instance);
        await Assert.That(counterField).IsNotNull();
        counterField!.SetValue(partitioner, uint.MaxValue - 100);

        // Call partition many times around the overflow point
        for (int i = 0; i < 200; i++)
        {
            int partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, 7);
            await Assert.That(partition).IsGreaterThanOrEqualTo(0);
            await Assert.That(partition).IsLessThan(7);
        }
    }

    [Test]
    public async Task Partition_AtUIntMaxValue_HandlesOverflowCorrectly()
    {
        var partitioner = new RoundRobinPartitioner();
        const int PartitionCount = 10;

        // Set counter to uint.MaxValue - 1 so next increment wraps to 0
        FieldInfo? counterField = typeof(RoundRobinPartitioner).GetField("_counter",
            BindingFlags.NonPublic | BindingFlags.Instance);
        await Assert.That(counterField).IsNotNull();
        counterField!.SetValue(partitioner, uint.MaxValue - 1);

        // Get partition right before overflow
        int beforeOverflow = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        await Assert.That(beforeOverflow).IsGreaterThanOrEqualTo(0);
        await Assert.That(beforeOverflow).IsLessThan(PartitionCount);

        // Get partition at overflow (counter wraps from uint.MaxValue to 0)
        int atOverflow = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        await Assert.That(atOverflow).IsGreaterThanOrEqualTo(0);
        await Assert.That(atOverflow).IsLessThan(PartitionCount);

        // Get partition after overflow
        int afterOverflow = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
        await Assert.That(afterOverflow).IsGreaterThanOrEqualTo(0);
        await Assert.That(afterOverflow).IsLessThan(PartitionCount);
    }

    [Test]
    public async Task Partition_ConcurrentCalls_AllReturnValidPartitions()
    {
        var partitioner = new RoundRobinPartitioner();
        const int ThreadCount = 10;
        const int CallsPerThread = 1000;
        const int PartitionCount = 7;

        bool allValid = true;
        var tasks = new List<Task>();

        for (int t = 0; t < ThreadCount; t++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (int i = 0; i < CallsPerThread; i++)
                {
                    int partition = partitioner.Partition("test-topic", ReadOnlySpan<byte>.Empty, true, PartitionCount);
                    if (partition < 0 || partition >= PartitionCount)
                    {
                        allValid = false;
                    }
                }
            }));
        }

        await Task.WhenAll(tasks);
        await Assert.That(allValid).IsTrue();
    }
}

public class LibrdkafkaPartitionerTests
{
    private static readonly LibrdkafkaHashVector[] s_hashVectors =
    [
        new("kafka", 10, Crc32: 0x5bbc7517, Crc32Partition: 9, Fnv1A: 0x0d33c4e1, Fnv1APartition: 5),
        new("user-123", 10, Crc32: 0xa2686a4e, Crc32Partition: 0, Fnv1A: 0x736c336d, Fnv1APartition: 3),
        new("order-123", 12, Crc32: 0x0a2544a5, Crc32Partition: 1, Fnv1A: 0x5af730e6, Fnv1APartition: 6),
        new("giberish123456789", 50, Crc32: 0x7b3a8e3f, Crc32Partition: 21, Fnv1A: 0x77a58295, Fnv1APartition: 23)
    ];

    [Test]
    public async Task ConsistentPartitioner_MatchesLibrdkafkaCrc32Vectors()
    {
        var partitioner = new ConsistentPartitioner();

        foreach (LibrdkafkaHashVector vector in s_hashVectors)
        {
            byte[] key = Encoding.UTF8.GetBytes(vector.Key);

            await Assert.That(LibrdkafkaCrc32.Hash(key)).IsEqualTo(vector.Crc32);
            await Assert.That(partitioner.Partition("topic", key, keyIsNull: false, vector.PartitionCount))
                .IsEqualTo(vector.Crc32Partition);
        }
    }

    [Test]
    public async Task ConsistentPartitioner_NullAndEmptyKeys_MapToSinglePartition()
    {
        var partitioner = new ConsistentPartitioner();

        await Assert.That(partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: true, 17))
            .IsEqualTo(0);
        await Assert.That(partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: false, 17))
            .IsEqualTo(0);
    }

    [Test]
    public async Task Fnv1APartitioner_MatchesLibrdkafkaVectors()
    {
        var partitioner = new Fnv1APartitioner();

        foreach (LibrdkafkaHashVector vector in s_hashVectors)
        {
            byte[] key = Encoding.UTF8.GetBytes(vector.Key);

            await Assert.That(Fnv1A.Hash(key)).IsEqualTo(vector.Fnv1A);
            await Assert.That(partitioner.Partition("topic", key, keyIsNull: false, vector.PartitionCount))
                .IsEqualTo(vector.Fnv1APartition);
        }
    }

    [Test]
    public async Task Fnv1APartitioner_NullAndEmptyKeys_MapToSinglePartition()
    {
        var partitioner = new Fnv1APartitioner();
        int expected = (int)(Fnv1A.Hash(ReadOnlySpan<byte>.Empty) % 17u);

        await Assert.That(Fnv1A.Hash(ReadOnlySpan<byte>.Empty)).IsEqualTo(0x7ee3623bu);
        await Assert.That(expected).IsEqualTo(0);
        await Assert.That(partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: true, 17))
            .IsEqualTo(expected);
        await Assert.That(partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: false, 17))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task Murmur2Partitioner_NullAndEmptyKeys_MapToSinglePartition()
    {
        var partitioner = new Murmur2Partitioner();
        const int ExpectedPartition = 11; // Empty-key hash 0x106e08d9 modulo 17.

        await Assert.That(partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: true, 17))
            .IsEqualTo(ExpectedPartition);
        await Assert.That(partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: false, 17))
            .IsEqualTo(ExpectedPartition);
    }

    [Test]
    public async Task Murmur2RandomPartitioner_EmptyNonNullKey_UsesMurmur2()
    {
        var partitioner = new Murmur2RandomPartitioner();

        await Assert.That(partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: false, 17))
            .IsEqualTo(Murmur2.Partition(ReadOnlySpan<byte>.Empty, 17));
    }

    [Test]
    public async Task Fnv1ARandomPartitioner_EmptyNonNullKey_UsesFnv1A()
    {
        var partitioner = new Fnv1ARandomPartitioner();
        int expected = (int)(Fnv1A.Hash(ReadOnlySpan<byte>.Empty) % 17u);

        await Assert.That(partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: false, 17))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task ConsistentRandomPartitioner_NonEmptyKeys_MatchLibrdkafkaCrc32Vectors()
    {
        var partitioner = new ConsistentRandomPartitioner();

        foreach (LibrdkafkaHashVector vector in s_hashVectors)
        {
            byte[] key = Encoding.UTF8.GetBytes(vector.Key);

            await Assert.That(partitioner.Partition("topic", key, keyIsNull: false, vector.PartitionCount))
                .IsEqualTo(vector.Crc32Partition);
        }

        // Confluent's default routes "order-123" over eight partitions to 5; Dekaf's Murmur2 default picks 1.
        await Assert.That(partitioner.Partition("topic", "order-123"u8, keyIsNull: false, 8)).IsEqualTo(5);
        await Assert.That(new DefaultPartitioner().Partition("topic", "order-123"u8, keyIsNull: false, 8))
            .IsEqualTo(1);
    }

    [Test]
    public async Task ConsistentRandomPartitioner_EmptyKey_UsesRandomPartition()
    {
        var partitioner = new ConsistentRandomPartitioner();

        for (int i = 0; i < 20; i++)
        {
            int partition = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, keyIsNull: false, 17);

            await Assert.That(partition).IsGreaterThanOrEqualTo(0);
            await Assert.That(partition).IsLessThan(17);
        }
    }

    [Test]
    public async Task RandomPartitioner_IgnoresKeyAndReturnsValidPartitions()
    {
        var partitioner = new RandomPartitioner();

        for (int i = 0; i < 20; i++)
        {
            int partition = partitioner.Partition("topic", "same-key"u8, keyIsNull: false, 17);

            await Assert.That(partition).IsGreaterThanOrEqualTo(0);
            await Assert.That(partition).IsLessThan(17);
        }
    }

    private sealed record LibrdkafkaHashVector(
        string Key,
        int PartitionCount,
        uint Crc32,
        int Crc32Partition,
        uint Fnv1A,
        int Fnv1APartition);
}

public class SinglePartitionFastPathTests
{
    private const string Topic = "single-partition-transition";
    private const int MultiPartitionCount = 7;
    private const int RandomState = 0x1234_5678;

    [Test]
    [Arguments(typeof(DefaultPartitioner), true, "")]
    [Arguments(typeof(StickyPartitioner), true, "")]
    [Arguments(typeof(RoundRobinPartitioner), false, "key")]
    [Arguments(typeof(RandomPartitioner), false, "key")]
    [Arguments(typeof(ConsistentPartitioner), false, "key")]
    [Arguments(typeof(ConsistentRandomPartitioner), true, "")]
    [Arguments(typeof(Murmur2Partitioner), false, "key")]
    [Arguments(typeof(Murmur2RandomPartitioner), true, "")]
    [Arguments(typeof(Fnv1APartitioner), false, "key")]
    [Arguments(typeof(Fnv1ARandomPartitioner), true, "")]
    public async Task Partition_SinglePartition_DoesNotChangeSubsequentSequence(
        Type partitionerType,
        bool keyIsNull,
        string keyText)
    {
        IPartitioner warmedPartitioner = CreatePartitioner(partitionerType);
        IPartitioner freshPartitioner = CreatePartitioner(partitionerType);
        // Random partitioners on .NET 6+ draw from Random.Shared and keep no per-instance state,
        // so only seeded sequences can be compared.
        bool deterministic = TrySetRandomState(warmedPartitioner, RandomState)
            & TrySetRandomState(freshPartitioner, RandomState);
        byte[] key = Encoding.UTF8.GetBytes(keyText);

        for (int i = 0; i < 32; i++)
        {
            await Assert.That(warmedPartitioner.Partition(Topic, key, keyIsNull, partitionCount: 1))
                .IsEqualTo(0)
                .Because($"{partitionerType.Name} must return the only available partition");
        }

        for (int i = 0; i < 32; i++)
        {
            int actual = warmedPartitioner.Partition(Topic, key, keyIsNull, MultiPartitionCount);
            int expected = freshPartitioner.Partition(Topic, key, keyIsNull, MultiPartitionCount);
            if (!deterministic)
            {
                await Assert.That(actual).IsGreaterThanOrEqualTo(0).And.IsLessThan(MultiPartitionCount);
                continue;
            }

            await Assert.That(actual)
                .IsEqualTo(expected)
                .Because($"single-partition calls must not advance {partitionerType.Name} state");
        }
    }

    private static IPartitioner CreatePartitioner(Type partitionerType)
    {
        if (partitionerType == typeof(DefaultPartitioner))
        {
            return new DefaultPartitioner();
        }

        if (partitionerType == typeof(StickyPartitioner))
        {
            return new StickyPartitioner();
        }

        return (IPartitioner)(Activator.CreateInstance(partitionerType)
            ?? throw new InvalidOperationException($"Could not create {partitionerType.Name}."));
    }

    // Returns false when the partitioner draws from shared randomness that cannot be seeded.
    private static bool TrySetRandomState(IPartitioner partitioner, int state)
    {
        FieldInfo? selectorField = partitioner.GetType().GetField(
            "_randomPartitionSelector",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (selectorField?.GetValue(partitioner) is not { } selector)
        {
            return true;
        }

        FieldInfo? stateField = selector.GetType().GetField(
            "_state",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (stateField is null)
        {
            return false;
        }

        stateField.SetValue(selector, state);
        return true;
    }
}
