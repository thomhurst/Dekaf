using System.Buffers;
using Dekaf.Compression;
using Dekaf.Fuzzing;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Protocol;

public class RecordBatchFuzzCorpusTests
{
    private static readonly string[] s_expectedCorpusNames =
    [
        "brotli-corrupt",
        "brotli-valid",
        "gzip-corrupt",
        "gzip-valid",
        "lz4-corrupt",
        "lz4-invalid-block-size",
        "lz4-oversized-block",
        "lz4-valid",
        "none-corrupt",
        "none-valid",
        "record-batch-corrupt-crc",
        "record-batch-hostile-header-count",
        "record-batch-hostile-max-length",
        "record-batch-hostile-negative-length",
        "record-batch-hostile-record-count",
        "record-batch-truncated-header",
        "record-batch-truncated-record",
        "record-batch-valid",
        "record-batch-valid-crc",
        "snappy-corrupt",
        "snappy-valid",
        "zstd-corrupt",
        "zstd-oversized-skippable-frame",
        "zstd-valid"
    ];

    private static readonly RecordBatchFuzzOperation[] s_codecOperations =
    [
        RecordBatchFuzzOperation.None,
        RecordBatchFuzzOperation.Gzip,
        RecordBatchFuzzOperation.Snappy,
        RecordBatchFuzzOperation.Lz4,
        RecordBatchFuzzOperation.Zstd,
        RecordBatchFuzzOperation.Brotli
    ];

    [Test]
    public async Task OperationCount_MatchesOperationEnum()
    {
        await Assert.That(RecordBatchFuzzTarget.OperationCount)
            .IsEqualTo(Enum.GetValues<RecordBatchFuzzOperation>().Length);
    }

    [Test]
    public void OperationDispatch_HandlesEveryEnumValue()
    {
        byte[] input = new byte[64];

        foreach (RecordBatchFuzzOperation operation in Enum.GetValues<RecordBatchFuzzOperation>())
        {
            input[0] = RecordBatchFuzzTarget.GetSelector(operation);
            RecordBatchFuzzTarget.Run(input);

            input[0] = RecordBatchFuzzTarget.GetSelector(operation, segmented: true);
            RecordBatchFuzzTarget.Run(input);
        }
    }

    [Test]
    public async Task CodecOperations_CoverEveryCompressionType()
    {
        IEnumerable<CompressionType> compressionTypes = s_codecOperations
            .Select(RecordBatchFuzzTarget.GetCompressionType)
            .OfType<CompressionType>();

        await Assert.That(compressionTypes).IsEquivalentTo(Enum.GetValues<CompressionType>());
    }

    [Test]
    public async Task CheckedInCorpus_ManifestIsExact()
    {
        await Assert.That(RecordBatchFuzzCorpus.LoadEmbedded().Select(seed => seed.Name))
            .IsEquivalentTo(s_expectedCorpusNames);
    }

    [Test]
    public async Task CheckedInCorpus_HasValidAndCorruptSeedForEveryCodec()
    {
        IReadOnlyList<RecordBatchFuzzCorpusSeed> seeds = RecordBatchFuzzCorpus.LoadEmbedded();

        foreach (RecordBatchFuzzOperation operation in s_codecOperations)
        {
            string prefix = $"{operation.ToString().ToLowerInvariant()}-";
            RecordBatchFuzzCorpusSeed[] codecSeeds = seeds.Where(seed => seed.Name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

            await Assert.That(codecSeeds.Select(seed => seed.Name)).Contains($"{prefix}valid");
            await Assert.That(codecSeeds.Select(seed => seed.Name)).Contains($"{prefix}corrupt");
            foreach (RecordBatchFuzzCorpusSeed seed in codecSeeds)
            {
                await Assert.That(RecordBatchFuzzTarget.GetOperation(seed.Data[0]))
                    .IsEqualTo((RecordBatchFuzzOperation?)operation);
            }
        }
    }

    [Test]
    public async Task CheckedInCorpus_CoversBatchCrcAndTruncationPaths()
    {
        IEnumerable<string> names = RecordBatchFuzzCorpus.LoadEmbedded().Select(seed => seed.Name);

        await Assert.That(names).Contains("record-batch-valid");
        await Assert.That(names).Contains("record-batch-valid-crc");
        await Assert.That(names).Contains("record-batch-corrupt-crc");
        await Assert.That(names).Contains("record-batch-truncated-header");
        await Assert.That(names).Contains("record-batch-truncated-record");
        await Assert.That(names).Contains("record-batch-hostile-negative-length");
        await Assert.That(names).Contains("record-batch-hostile-max-length");
        await Assert.That(names).Contains("record-batch-hostile-record-count");
        await Assert.That(names).Contains("record-batch-hostile-header-count");
    }

    [Test]
    public void CheckedInValidSeeds_ExecuteWithoutExpectedParseFailure()
    {
        foreach (RecordBatchFuzzCorpusSeed seed in RecordBatchFuzzCorpus.LoadEmbedded().Where(seed => seed.Name.EndsWith("-valid", StringComparison.Ordinal)))
        {
            RecordBatchFuzzTarget.Execute(seed.Data);
        }
    }

    [Test]
    public void ValidCrcSeed_ExecutesWithoutFailure()
    {
        RecordBatchFuzzCorpusSeed seed = RecordBatchFuzzCorpus.LoadEmbedded().Single(seed => seed.Name == "record-batch-valid-crc");

        RecordBatchFuzzTarget.Execute(seed.Data);
    }

    [Test]
    public async Task CorruptCrcSeed_IsRejectedAsMalformedProtocolData()
    {
        RecordBatchFuzzCorpusSeed seed = RecordBatchFuzzCorpus.LoadEmbedded().Single(seed => seed.Name == "record-batch-corrupt-crc");

        await Assert.That(() => RecordBatchFuzzTarget.Execute(seed.Data))
            .ThrowsExactly<MalformedProtocolDataException>();
    }

    [Test]
    public async Task CorruptZstdSeed_IsRejectedAsInvalidData()
    {
        RecordBatchFuzzCorpusSeed seed = RecordBatchFuzzCorpus.LoadEmbedded().Single(seed => seed.Name == "zstd-corrupt");

        await Assert.That(() => RecordBatchFuzzTarget.Execute(seed.Data))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task MalformedLz4Seed_IsRejectedAsInvalidData()
    {
        RecordBatchFuzzCorpusSeed seed = RecordBatchFuzzCorpus.LoadEmbedded().Single(seed => seed.Name == "lz4-invalid-block-size");

        await Assert.That(() => RecordBatchFuzzTarget.Execute(seed.Data))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task OversizedLz4BlockSeed_IsRejectedAsInvalidData()
    {
        RecordBatchFuzzCorpusSeed seed = RecordBatchFuzzCorpus.LoadEmbedded().Single(seed => seed.Name == "lz4-oversized-block");

        await Assert.That(() => RecordBatchFuzzTarget.Execute(seed.Data))
            .ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public void CheckedInCorpus_ReplaysWithoutUnexpectedFailures()
    {
        foreach (RecordBatchFuzzCorpusSeed seed in RecordBatchFuzzCorpus.LoadEmbedded())
        {
            RecordBatchFuzzTarget.Run(seed.Data);

            byte[] segmentedInput = seed.Data.ToArray();
            segmentedInput[0] |= RecordBatchFuzzTarget.SegmentedInputMask;
            RecordBatchFuzzTarget.Run(segmentedInput);
        }
    }

    [Test]
    public void DeterministicShortCodecInputs_DoNotThrowUnexpectedExceptions()
    {
        var random = new Random(1612);

        foreach (RecordBatchFuzzOperation operation in s_codecOperations)
        {
            for (int payloadLength = 0; payloadLength <= 64; payloadLength++)
            {
                byte[] input = new byte[payloadLength + 1];
                input[0] = RecordBatchFuzzTarget.GetSelector(
                    operation,
                    segmented: (payloadLength & 1) != 0);
                random.NextBytes(input.AsSpan(1));

                RecordBatchFuzzTarget.Run(input);
            }
        }
    }

    [Test]
    public async Task GzipExpansionBeyondOutputLimit_IsRejectedWithoutAllocatingUnboundedOutput()
    {
        byte[] source = new byte[RecordBatchFuzzTarget.MaxOutputLength + 1];
        var compressed = new ArrayBufferWriter<byte>();
        new GzipCompressionCodec().Compress(new ReadOnlySequence<byte>(source), compressed);
        byte[] input = new byte[compressed.WrittenCount + 1];
        input[0] = RecordBatchFuzzTarget.GetSelector(RecordBatchFuzzOperation.Gzip);
        compressed.WrittenSpan.CopyTo(input.AsSpan(1));

        await Assert.That(() => RecordBatchFuzzTarget.Execute(input))
            .ThrowsExactly<FuzzOutputLimitExceededException>();
    }

    [Test]
    public async Task CompressedBatchExpansionBeyondOutputLimit_IsRejected()
    {
        using var batch = new RecordBatch
        {
            Records =
            [
                new Record
                {
                    Value = new byte[RecordBatchFuzzTarget.MaxOutputLength + 1]
                }
            ]
        };
        var encodedBatch = new ArrayBufferWriter<byte>();
        batch.Write(encodedBatch, CompressionType.Gzip);
        byte[] input = new byte[encodedBatch.WrittenCount + 1];
        input[0] = RecordBatchFuzzTarget.GetSelector(RecordBatchFuzzOperation.RecordBatch);
        encodedBatch.WrittenSpan.CopyTo(input.AsSpan(1));

        await Assert.That(() => RecordBatchFuzzTarget.Execute(input))
            .ThrowsExactly<FuzzOutputLimitExceededException>();
    }

    [Test]
    public async Task SequenceCrc_MatchesContiguousCrcAtEverySplit()
    {
        byte[] data = Enumerable.Range(0, 257).Select(value => (byte)value).ToArray();
        uint expected = Crc32C.Compute(data);

        for (int split = 0; split <= data.Length; split++)
        {
            var first = new CrcSegment(data.AsMemory(0, split));
            CrcSegment last = first.Append(data.AsMemory(split));
            var sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);

            await Assert.That(Crc32C.Compute(sequence)).IsEqualTo(expected);
        }
    }

    private sealed class CrcSegment : ReadOnlySequenceSegment<byte>
    {
        public CrcSegment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }

        public CrcSegment Append(ReadOnlyMemory<byte> memory)
        {
            var segment = new CrcSegment(memory)
            {
                RunningIndex = RunningIndex + Memory.Length
            };
            Next = segment;
            return segment;
        }
    }
}
