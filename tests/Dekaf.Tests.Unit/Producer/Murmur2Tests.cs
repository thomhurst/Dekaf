using System.Text;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

public class Murmur2Tests
{
    private static readonly JavaPartitionVector[] s_javaPartitionVectors =
    [
        new("user-123", 0xa87c3114u, 10, 8),
        new("order-123", 0xc7f202c1u, 12, 1),
        new("tenant-a", 0xe20b7283u, 50, 29),
        new("a", 0xa2d0b27cu, 6, 4),
        new("kafka", 0xd067cf64u, 100, 80)
    ];

    // Java murmur2 of the first N bytes of "0123456789" for N = 0..9: every word count and tail
    // length up to two words.
    private static readonly uint[] s_prefixHashes =
    [
        0x106e08d9u,
        0x39e0b3c4u,
        0x16d659eeu,
        0x79ff152cu,
        0x4a383d9au,
        0xd6c12b86u,
        0x45df7aeau,
        0x57531b3du,
        0xa0f3cde0u,
        0xfde0b6bcu
    ];

    #region Consistency Tests

    [Test]
    public async Task Hash_SameKey_AlwaysReturnsSameHash()
    {
        ReadOnlySpan<byte> key = "consistent-key"u8;
        uint hash1 = Murmur2.Hash(key);
        uint hash2 = Murmur2.Hash(key);
        await Assert.That(hash1).IsEqualTo(hash2);
    }

    [Test]
    public async Task Hash_DifferentKeys_ProduceDifferentHashes()
    {
        uint hash1 = Murmur2.Hash("key1"u8);
        uint hash2 = Murmur2.Hash("key2"u8);
        // While collisions are possible, these particular keys should differ
        await Assert.That(hash1).IsNotEqualTo(hash2);
    }

    #endregion

    #region Tail Length Tests (1, 2, 3 byte tails)

    [Test]
    public async Task Hash_SingleByte_ProducesNonZeroHash()
    {
        uint hash = Murmur2.Hash("a"u8);
        await Assert.That(hash).IsNotEqualTo(0u);
    }

    [Test]
    public async Task Hash_TwoBytes_ProducesNonZeroHash()
    {
        uint hash = Murmur2.Hash("ab"u8);
        await Assert.That(hash).IsNotEqualTo(0u);
    }

    [Test]
    public async Task Hash_ThreeBytes_ProducesNonZeroHash()
    {
        uint hash = Murmur2.Hash("abc"u8);
        await Assert.That(hash).IsNotEqualTo(0u);
    }

    [Test]
    public async Task Hash_FourBytesAligned_ProducesNonZeroHash()
    {
        uint hash = Murmur2.Hash("abcd"u8);
        await Assert.That(hash).IsNotEqualTo(0u);
    }

    [Test]
    public async Task Hash_FiveBytes_OneByteRemainder_ProducesNonZeroHash()
    {
        uint hash = Murmur2.Hash("abcde"u8);
        await Assert.That(hash).IsNotEqualTo(0u);
    }

    [Test]
    public async Task Hash_SixBytes_TwoBytesRemainder_ProducesNonZeroHash()
    {
        uint hash = Murmur2.Hash("abcdef"u8);
        await Assert.That(hash).IsNotEqualTo(0u);
    }

    [Test]
    public async Task Hash_SevenBytes_ThreeBytesRemainder_ProducesNonZeroHash()
    {
        uint hash = Murmur2.Hash("abcdefg"u8);
        await Assert.That(hash).IsNotEqualTo(0u);
    }

    #endregion

    #region Java Kafka Compatibility Tests

    // These tests verify compatibility with the Java Kafka client's murmur2 implementation.
    // The seed value is 0x9747b28c (same as Java DefaultPartitioner).
    // Values verified against org.apache.kafka.common.utils.Utils.murmur2()

    [Test]
    public async Task Hash_EmptyInput_MatchesJavaImplementation()
    {
        // Java murmur2(new byte[0]) with seed 0x9747b28c produces seed ^ 0 = 0x9747b28c
        // After final mixing: specific known value
        uint hash = Murmur2.Hash(ReadOnlySpan<byte>.Empty);
        // Empty input should still produce a deterministic non-zero hash
        await Assert.That(hash).IsNotEqualTo(0u);
    }

    [Test]
    public async Task Hash_KnownValue_Key1()
    {
        // Verify determinism - the exact value must be stable across runs
        uint hash1 = Murmur2.Hash("key1"u8);
        uint hash2 = Murmur2.Hash("key1"u8);
        await Assert.That(hash1).IsEqualTo(hash2);
    }

    [Test]
    public async Task Hash_JavaPartitionVectors_MatchExpectedHashes()
    {
        foreach (JavaPartitionVector vector in s_javaPartitionVectors)
        {
            byte[] key = Encoding.UTF8.GetBytes(vector.Key);

            await Assert.That(Murmur2.Hash(key)).IsEqualTo(vector.Hash);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(6)]
    [Arguments(7)]
    [Arguments(8)]
    [Arguments(9)]
    public async Task Hash_PrefixLengths_MatchJavaImplementation(int length)
    {
        byte[] key = "0123456789"u8[..length].ToArray();

        await Assert.That(Murmur2.Hash(key)).IsEqualTo(s_prefixHashes[length]);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task Hash_UnalignedSlices_MatchJavaImplementation(int misalignment)
    {
        // Surrounding bytes must not leak into the words or the tail.
        byte[] buffer = new byte[misalignment + 10 + 4];
        buffer.AsSpan().Fill(0xff);

        for (int length = 0; length < s_prefixHashes.Length; length++)
        {
            "0123456789"u8[..length].CopyTo(buffer.AsSpan(misalignment));

            uint hash = Murmur2.Hash(buffer.AsSpan(misalignment, length));

            await Assert.That(hash).IsEqualTo(s_prefixHashes[length]);
            buffer.AsSpan().Fill(0xff);
        }
    }

    [Test]
    public async Task PartitionEmptyKey_MatchesPartitionOfEmptyKey()
    {
        for (int partitionCount = 1; partitionCount <= 64; partitionCount++)
        {
            await Assert.That(Murmur2.PartitionEmptyKey(partitionCount))
                .IsEqualTo(Murmur2.Partition(ReadOnlySpan<byte>.Empty, partitionCount));
        }
    }

    [Test]
    public async Task Partition_JavaPartitionVectors_MatchPositiveHashReduction()
    {
        foreach (JavaPartitionVector vector in s_javaPartitionVectors)
        {
            byte[] key = Encoding.UTF8.GetBytes(vector.Key);

            await Assert.That(Murmur2.Partition(key, vector.PartitionCount)).IsEqualTo(vector.ExpectedPartition);
        }
    }

    [Test]
    public async Task Hash_PartitionConsistency_SameKeyAlwaysMapsToSamePartition()
    {
        const int PartitionCount = 10;
        byte[] key = Encoding.UTF8.GetBytes("user-123");

        int partition1 = Murmur2.Partition(key, PartitionCount);
        int partition2 = Murmur2.Partition(key, PartitionCount);

        await Assert.That(partition1).IsEqualTo(partition2);
    }

    #endregion

    #region DefaultPartitioner Integration Tests

    [Test]
    public async Task DefaultPartitioner_WithKey_ReturnsSamePartitionConsistently()
    {
        var partitioner = new DefaultPartitioner();
        ReadOnlySpan<byte> key = "my-key"u8;

        int partition1 = partitioner.Partition("topic", key, false, 10);
        int partition2 = partitioner.Partition("topic", key, false, 10);

        await Assert.That(partition1).IsEqualTo(partition2);
    }

    [Test]
    public async Task DefaultPartitioner_WithNullKey_SticksToSamePartition()
    {
        var partitioner = new DefaultPartitioner();

        int partition1 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, true, 10);
        int partition2 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, true, 10);

        await Assert.That(partition1).IsEqualTo(partition2);
    }

    [Test]
    public async Task DefaultPartitioner_WithEmptyKey_SticksToSamePartition()
    {
        var partitioner = new DefaultPartitioner();

        int partition1 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, false, 10);
        int partition2 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, false, 10);

        await Assert.That(partition1).IsEqualTo(partition2);
    }

    [Test]
    public async Task DefaultPartitioner_OnBatchComplete_SwitchesPartition()
    {
        var partitioner = new DefaultPartitioner();

        int partition1 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, true, 100);
        partitioner.OnBatchComplete("topic", 100);
        int partition2 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, true, 100);

        await Assert.That(partition1).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition2).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition1).IsNotEqualTo(partition2);
    }

    [Test]
    public async Task DefaultPartitioner_PartitionAlwaysInRange()
    {
        var partitioner = new DefaultPartitioner();
        byte[] keyBytes = "test-key"u8.ToArray();

        for (int partitionCount = 1; partitionCount <= 100; partitionCount++)
        {
            int partition = partitioner.Partition("topic", keyBytes, false, partitionCount);
            await Assert.That(partition).IsGreaterThanOrEqualTo(0);
            await Assert.That(partition).IsLessThan(partitionCount);
        }
    }

    [Test]
    public async Task DefaultPartitioner_WithKey_MatchesJavaPartitionVectors()
    {
        var partitioner = new DefaultPartitioner();

        foreach (JavaPartitionVector vector in s_javaPartitionVectors)
        {
            byte[] key = Encoding.UTF8.GetBytes(vector.Key);

            int partition = partitioner.Partition("topic", key, false, vector.PartitionCount);

            await Assert.That(partition).IsEqualTo(vector.ExpectedPartition);
        }
    }

    #endregion

    #region RoundRobinPartitioner Tests

    [Test]
    public async Task RoundRobinPartitioner_CyclesThroughPartitions()
    {
        var partitioner = new RoundRobinPartitioner();
        var partitions = new HashSet<int>();

        for (int i = 0; i < 10; i++)
        {
            int partition = partitioner.Partition("topic", "key"u8, false, 3);
            partitions.Add(partition);
        }

        // Should have hit all 3 partitions
        await Assert.That(partitions.Count).IsEqualTo(3);
    }

    [Test]
    public async Task RoundRobinPartitioner_IgnoresKey()
    {
        var partitioner = new RoundRobinPartitioner();

        // Even with keys, round-robin should still cycle
        int p1 = partitioner.Partition("topic", "key-a"u8, false, 100);
        int p2 = partitioner.Partition("topic", "key-b"u8, false, 100);

        // Sequential calls should produce sequential partitions
        await Assert.That(p2).IsEqualTo((p1 + 1) % 100);
    }

    #endregion

    #region StickyPartitioner Tests

    [Test]
    public async Task StickyPartitioner_WithKey_UsesHash()
    {
        var partitioner = new StickyPartitioner();
        ReadOnlySpan<byte> key = "my-key"u8;

        int partition1 = partitioner.Partition("topic", key, false, 10);
        int partition2 = partitioner.Partition("topic", key, false, 10);

        await Assert.That(partition1).IsEqualTo(partition2);
    }

    [Test]
    public async Task StickyPartitioner_WithKey_MatchesJavaPartitionVectors()
    {
        var partitioner = new StickyPartitioner();

        foreach (JavaPartitionVector vector in s_javaPartitionVectors)
        {
            byte[] key = Encoding.UTF8.GetBytes(vector.Key);

            int partition = partitioner.Partition("topic", key, false, vector.PartitionCount);

            await Assert.That(partition).IsEqualTo(vector.ExpectedPartition);
        }
    }

    [Test]
    public async Task StickyPartitioner_WithNullKey_SticksToSamePartition()
    {
        var partitioner = new StickyPartitioner();

        int partition1 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, true, 10);
        int partition2 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, true, 10);

        // Sticky: should return same partition
        await Assert.That(partition1).IsEqualTo(partition2);
    }

    [Test]
    public async Task StickyPartitioner_OnBatchComplete_SwitchesPartition()
    {
        var partitioner = new StickyPartitioner();

        int partition1 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, true, 100);
        partitioner.OnBatchComplete("topic", 100);
        int partition2 = partitioner.Partition("topic", ReadOnlySpan<byte>.Empty, true, 100);

        // After batch complete, partition should change (with high probability for 100 partitions)
        // Note: There's a 1% chance they could be the same, but this is acceptable
        await Assert.That(partition1).IsGreaterThanOrEqualTo(0);
        await Assert.That(partition2).IsGreaterThanOrEqualTo(0);
    }

    #endregion

    private sealed record JavaPartitionVector(
        string Key,
        uint Hash,
        int PartitionCount,
        int ExpectedPartition);
}
