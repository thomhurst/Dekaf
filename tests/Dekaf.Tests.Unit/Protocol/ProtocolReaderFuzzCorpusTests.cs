using System.Buffers.Binary;
using Dekaf.Fuzzing;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Protocol;

public class ProtocolReaderFuzzCorpusTests
{
    private static readonly ProtocolReaderOperation[] s_requiredProductionOperations =
    [
        ProtocolReaderOperation.ReadArrayWithState,
        ProtocolReaderOperation.ReadCompactArrayWithState,
        ProtocolReaderOperation.ReadCompactNullableArrayWithState,
        ProtocolReaderOperation.ReadArrayIntoWithState,
        ProtocolReaderOperation.ReadCompactArrayIntoWithState,
        ProtocolReaderOperation.ReadCompactNonNullableString,
        ProtocolReaderOperation.ReadRawBytes,
        ProtocolReaderOperation.ReadMemorySlice,
        ProtocolReaderOperation.Skip,
        ProtocolReaderOperation.ReadNullableArrayWithState
    ];

    private static readonly IReadOnlyDictionary<string, ProtocolReaderOperation> s_expectedCorpusOperations =
        new Dictionary<string, ProtocolReaderOperation>(StringComparer.Ordinal)
        {
            ["corrupt-varint"] = ProtocolReaderOperation.ReadUnsignedVarInt,
            ["hostile-length"] = ProtocolReaderOperation.ReadBytes,
            ["overflow-varint-fifth-byte"] = ProtocolReaderOperation.ReadUnsignedVarInt,
            ["overflow-varlong-tenth-byte"] = ProtocolReaderOperation.ReadVarLong,
            ["truncated-fixed"] = ProtocolReaderOperation.ReadUuid,
            ["truncated-tagged-fields"] = ProtocolReaderOperation.SkipTaggedFields,
            ["valid-fixed"] = ProtocolReaderOperation.ReadUuid,
            ["valid-varint"] = ProtocolReaderOperation.ReadUnsignedVarInt
        };

    [Test]
    public async Task OperationSet_CoversProductionReaderPaths()
    {
        ProtocolReaderOperation[] operations = Enum.GetValues<ProtocolReaderOperation>();

        foreach (ProtocolReaderOperation requiredOperation in s_requiredProductionOperations)
        {
            await Assert.That(operations).Contains(requiredOperation);
        }
    }

    [Test]
    public async Task OperationCount_MatchesOperationEnum()
    {
        await Assert.That(ProtocolReaderFuzzTarget.OperationCount)
            .IsEqualTo(Enum.GetValues<ProtocolReaderOperation>().Length);
    }

    [Test]
    public void OperationDispatch_HandlesEveryEnumValue()
    {
        byte[] input = new byte[9];

        foreach (ProtocolReaderOperation operation in Enum.GetValues<ProtocolReaderOperation>())
        {
            input[0] = ProtocolReaderFuzzTarget.GetSelector(operation);
            ProtocolReaderFuzzTarget.Run(input);

            input[0] = ProtocolReaderFuzzTarget.GetSelector(operation, segmented: true);
            ProtocolReaderFuzzTarget.Run(input);
        }
    }

    [Test]
    public async Task CheckedInCorpus_SelectsNamedOperations()
    {
        foreach (ProtocolReaderCorpusSeed seed in ProtocolReaderCorpus.LoadEmbedded())
        {
            await Assert.That(ProtocolReaderFuzzTarget.GetOperation(seed.Data[0]))
                .IsEqualTo(s_expectedCorpusOperations[seed.Name]);
        }
    }

    [Test]
    public async Task LengthOperations_ReadInt32Counts()
    {
        byte[] input = new byte[304];
        BinaryPrimitives.WriteInt32BigEndian(input, 256);

        foreach (ProtocolReaderOperation operation in new[]
                 {
                     ProtocolReaderOperation.ReadRawBytes,
                     ProtocolReaderOperation.ReadMemorySlice,
                     ProtocolReaderOperation.Skip
                 })
        {
            await Assert.That(ExecuteAndGetRemaining(operation, input)).IsEqualTo(44);
        }
    }

    [Test]
    public async Task CheckedInCorpus_ReplaysWithoutUnexpectedFailures()
    {
        IReadOnlyList<ProtocolReaderCorpusSeed> seeds = ProtocolReaderCorpus.LoadEmbedded();

        await Assert.That(seeds.Select(seed => seed.Name)).IsEquivalentTo([
            "corrupt-varint",
            "hostile-length",
            "overflow-varint-fifth-byte",
            "overflow-varlong-tenth-byte",
            "truncated-fixed",
            "truncated-tagged-fields",
            "valid-fixed",
            "valid-varint"
        ]);

        foreach (ProtocolReaderCorpusSeed seed in seeds)
        {
            KafkaProtocolFuzzTarget.Run(seed.Data);

            byte[] segmentedInput = seed.Data.ToArray();
            segmentedInput[0] |= 0x80;
            KafkaProtocolFuzzTarget.Run(segmentedInput);
        }
    }

    private static long ExecuteAndGetRemaining(ProtocolReaderOperation operation, byte[] input)
    {
        var reader = new KafkaProtocolReader(input);
        ProtocolReaderFuzzTarget.Execute(operation, ref reader);
        return reader.Remaining;
    }
}
