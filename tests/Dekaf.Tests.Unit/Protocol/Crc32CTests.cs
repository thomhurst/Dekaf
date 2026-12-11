using System.Buffers;
using System.Runtime.Intrinsics.X86;
using Dekaf.Protocol.Records;
using ArmCrc32 = System.Runtime.Intrinsics.Arm.Crc32;

namespace Dekaf.Tests.Unit.Protocol;

public class Crc32CTests
{
    [Test]
    public async Task Compute_EmptyInput_ReturnsZero()
    {
        await Assert.That(Crc32C.Compute([])).IsEqualTo(0u);
    }

    [Test]
    public async Task Compute_KnownVector_ReturnsCastagnoliChecksum()
    {
        await Assert.That(Crc32C.Compute("123456789"u8)).IsEqualTo(0xE3069283u);
    }

    [Test]
    public async Task Compute_MixedLengths_MatchesBitwiseReference()
    {
        foreach (int length in MixedLengths())
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = ComputeBitwise(data);

            await Assert.That(Crc32C.Compute(data)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task Combine_MixedLengths_MatchesConcatenatedCompute()
    {
        foreach (int prefixLength in CombineLengths())
        {
            foreach (int suffixLength in CombineLengths())
            {
                byte[] prefix = CreateDeterministicBytes(prefixLength);
                byte[] suffix = CreateDeterministicBytes(suffixLength);
                byte[] combined = new byte[prefix.Length + suffix.Length];
                prefix.CopyTo(combined, 0);
                suffix.CopyTo(combined, prefix.Length);

                uint expected = Crc32C.Compute(combined);
                uint actual = Crc32C.Combine(
                    Crc32C.Compute(prefix),
                    Crc32C.Compute(suffix),
                    suffix.Length);

                await Assert.That(actual).IsEqualTo(expected);
            }
        }
    }

    [Test]
    public async Task CombineSoftwareShift_MixedLengths_MatchesConcatenatedCompute()
    {
        foreach (int prefixLength in CombineLengths())
        {
            foreach (int suffixLength in CombineLengths())
            {
                byte[] prefix = CreateDeterministicBytes(prefixLength);
                byte[] suffix = CreateDeterministicBytes(suffixLength);
                byte[] combined = [.. prefix, .. suffix];

                uint actual = Crc32C.ShiftCrc32CSoftware(Crc32C.Compute(prefix), suffix.Length)
                    ^ Crc32C.Compute(suffix);

                await Assert.That(actual).IsEqualTo(Crc32C.Compute(combined));
            }
        }
    }

    [Test]
    public async Task Combine_EveryByteCountBit_MatchesSoftwareShift()
    {
        var random = new Random(4923);
        int[] byteCounts = [.. Enumerable.Range(0, 31).Select(bit => 1 << bit), 5, 40, 12_345, 1_000_000, int.MaxValue];

        foreach (int byteCount in byteCounts)
        {
            for (int sample = 0; sample < 8; sample++)
            {
                uint prefixCrc = (uint)random.NextInt64(0, 1L << 32);

                await Assert.That(Crc32C.Combine(prefixCrc, 0u, byteCount))
                    .IsEqualTo(Crc32C.ShiftCrc32CSoftware(prefixCrc, byteCount));
            }
        }
    }

    [Test]
    public async Task Update_EverySplitPoint_MatchesCompute()
    {
        foreach (int length in new[] { 0, 1, 7, 40, 1535, 1537, 12_289, 262_145 })
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = Crc32C.Compute(data);
            int step = Math.Max(1, length / 64);

            for (int split = 0; split <= length; split += step)
            {
                uint actual = Crc32C.Update(Crc32C.Compute(data.AsSpan(0, split)), data.AsSpan(split));

                await Assert.That(actual).IsEqualTo(expected);
            }
        }
    }

    [Test]
    public async Task Compute_MultiSegmentSequence_MatchesContiguousCompute()
    {
        foreach (int length in new[] { 2, 41, 1537, 12_289, 262_145, 1_048_576 })
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = Crc32C.Compute(data);

            foreach (int split in new[] { 1, Math.Max(1, length / 3), Math.Max(1, length / 2), length - 1 })
            {
                ReadOnlySequence<byte> sequence = SequenceTestHelpers.CreateMultiSegmentSequence(data, split);

                await Assert.That(Crc32C.Compute(sequence)).IsEqualTo(expected);
            }
        }
    }

    [Test]
    public async Task ComputeSoftware_MixedLengths_MatchesBitwiseReference()
    {
        foreach (int length in MixedLengths())
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = ComputeBitwise(data);

            await Assert.That(Crc32C.ComputeSoftware(data)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task ComputeHardwareX86_WhenSupported_MatchesBitwiseReference()
    {
        if (!Sse42.IsSupported)
        {
            return;
        }

        foreach (int length in MixedLengths())
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = ComputeBitwise(data);

            await Assert.That(Crc32C.ComputeHardwareX86(data)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task ComputeHardwareX86Scalar_WhenSupported_MatchesBitwiseReference()
    {
        if (!Sse42.IsSupported)
        {
            return;
        }

        foreach (int length in MixedLengths())
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = ComputeBitwise(data);

            await Assert.That(Crc32C.ComputeHardwareX86Scalar(data)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task ComputeHardwareX86Optimized_WhenSupported_MatchesBitwiseReference()
    {
        if (!Sse42.X64.IsSupported)
        {
            return;
        }

        foreach (int length in MixedLengths())
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = ComputeBitwise(data);

            await Assert.That(Crc32C.ComputeHardwareX86Optimized(data)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task ComputeHardwareArm_WhenSupported_MatchesBitwiseReference()
    {
        if (!ArmCrc32.IsSupported)
        {
            return;
        }

        foreach (int length in MixedLengths())
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = ComputeBitwise(data);

            await Assert.That(Crc32C.ComputeHardwareArm(data)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task ComputeHardwareArmScalar_WhenSupported_MatchesBitwiseReference()
    {
        if (!ArmCrc32.IsSupported)
        {
            return;
        }

        foreach (int length in MixedLengths())
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = ComputeBitwise(data);

            await Assert.That(Crc32C.ComputeHardwareArmScalar(data)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task ComputeHardwareArmOptimized_WhenSupported_MatchesBitwiseReference()
    {
        if (!ArmCrc32.Arm64.IsSupported)
        {
            return;
        }

        foreach (int length in MixedLengths())
        {
            byte[] data = CreateDeterministicBytes(length);
            uint expected = ComputeBitwise(data);

            await Assert.That(Crc32C.ComputeHardwareArmOptimized(data)).IsEqualTo(expected);
        }
    }

    private static byte[] CreateDeterministicBytes(int length)
    {
        byte[] data = new byte[length];

        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 251) + (length * 17));
        }

        return data;
    }

    private static IEnumerable<int> MixedLengths()
    {
        for (int length = 0; length <= 512; length++)
        {
            yield return length;
        }

        foreach (int length in new[]
                 {
                     513, 777, 1024, 1535, 1536, 1537, 2048, 4096, 8191, 8192,
                     12_287, 12_288, 12_289, 16_384, 65_536, 262_143, 262_144,
                     262_145, 1_048_576
                 })
        {
            yield return length;
        }
    }

    private static int[] CombineLengths()
    {
        return [
        0, 1, 2, 3, 7, 8, 31, 32, 63, 64, 255, 512, 513, 1024, 4096, 65536, 1048576
    ];
    }

    private static uint ComputeBitwise(ReadOnlySpan<byte> data)
    {
        const uint Polynomial = 0x82F63B78;
        uint crc = 0xFFFFFFFFu;

        foreach (byte b in data)
        {
            crc ^= b;

            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ Polynomial : crc >> 1;
            }
        }

        return crc ^ 0xFFFFFFFFu;
    }
}
