using System.Buffers.Binary;
using Dekaf.Fuzzing;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Protocol;

public class ResponseParserFuzzCorpusTests
{
    [Test]
    public async Task Registry_CoversEveryConcreteResponseVersion()
    {
        string[] expected = typeof(IKafkaMessage).Assembly
            .GetTypes()
            .Where(static type => !type.IsAbstract && typeof(IKafkaResponse).IsAssignableFrom(type))
            .SelectMany(static type => SupportedVersions(type)
                .Select(version => $"{type.Name}.v{version}"))
            .Order(StringComparer.Ordinal)
            .ToArray();
        string[] actual = ResponseParserRegistry.Registrations
            .SelectMany(static registration => registration.SupportedVersions
                .Select(version => $"{registration.ResponseType.Name}.v{version}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        await Assert.That(actual).IsEquivalentTo(expected);
    }

    [Test]
    public async Task InputHeader_SelectsEveryRegisteredResponseVersion()
    {
        foreach (ResponseParserRegistration registration in ResponseParserRegistry.Registrations)
        {
            foreach (short version in registration.SupportedVersions)
            {
                byte[] input = ResponseParserFuzzTarget.CreateInput(registration.ApiKey, version, []);

                await Assert.That(ResponseParserFuzzTarget.TryGetSelection(
                    input,
                    out ResponseParserRegistration selected,
                    out bool segmented)).IsTrue();
                await Assert.That(selected).IsSameReferenceAs(registration);
                await Assert.That(segmented).IsFalse();
            }
        }
    }

    [Test]
    public async Task CheckedInCorpus_CoversEveryResponseVersion()
    {
        IReadOnlyList<ResponseParserCorpusSeed> seeds = ResponseParserCorpus.LoadEmbedded();
        string[] expectedNames = ResponseParserRegistry.Registrations
            .SelectMany(static registration => registration.SupportedVersions
                .Select(version => $"{registration.ResponseType.Name}.v{version}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        await Assert.That(seeds.Select(static seed => seed.Name).Order(StringComparer.Ordinal))
            .IsEquivalentTo(expectedNames);

        foreach (ResponseParserCorpusSeed seed in seeds)
        {
            await Assert.That(ResponseParserFuzzTarget.TryGetSelection(
                seed.Data,
                out ResponseParserRegistration registration,
                out bool segmented)).IsTrue();
            await Assert.That(seed.Name).IsEqualTo(
                $"{registration.ResponseType.Name}.v{ResponseParserFuzzTarget.GetVersion(seed.Data)}");
            await Assert.That(segmented).IsFalse();
        }
    }

    [Test]
    public async Task CheckedInCorpus_IncludesPopulatedNestedResponseFamilies()
    {
        var seedsByName = ResponseParserCorpus.LoadEmbedded()
            .ToDictionary(static seed => seed.Name, StringComparer.Ordinal);
        string[] populatedFamilies =
        [
            "DescribeConfigsResponse.v4",
            "DescribeGroupsResponse.v5",
            "FetchResponse.v18",
            "ListOffsetsResponse.v8",
            "MetadataResponse.v13",
            "OffsetFetchResponse.v9",
            "ProduceResponse.v12"
        ];

        foreach (string name in populatedFamilies)
        {
            ResponseParserCorpusSeed seed = seedsByName[name];
            bool containsNonZeroPayload = seed.Data
                .Skip(ResponseParserFuzzTarget.HeaderLength)
                .Any(static value => value != 0);

            await Assert.That(seed.Data.Length)
                .IsGreaterThan(ResponseParserFuzzTarget.HeaderLength + 40);
            await Assert.That(containsNonZeroPayload).IsTrue();
        }
    }

    [Test]
    public async Task CheckedInCorpus_ReplaysContiguousAndSegmented()
    {
        foreach (ResponseParserCorpusSeed seed in ResponseParserCorpus.LoadEmbedded())
        {
            await Assert.That(ResponseParserFuzzTarget.ParseValidInput(seed.Data)).IsEqualTo(0);

            byte[] segmented = seed.Data.ToArray();
            segmented[ResponseParserFuzzTarget.FlagsOffset] |= ResponseParserFuzzTarget.SegmentedInputFlag;
            await Assert.That(ResponseParserFuzzTarget.ParseValidInput(segmented)).IsEqualTo(0);
        }
    }

    [Test]
    public async Task CheckedInRegressionCorpus_RemainsExpectedParseFailure()
    {
        IReadOnlyList<ResponseParserCorpusSeed> seeds = ResponseParserCorpus.LoadEmbeddedRegressions();

        await Assert.That(seeds).IsNotEmpty();

        foreach (ResponseParserCorpusSeed seed in seeds)
        {
            await Assert.That(ResponseParserFuzzTarget.TryGetSelection(
                seed.Data,
                out _,
                out bool segmented)).IsTrue();
            await Assert.That(segmented).IsFalse();

            // Promoted crash inputs are intentionally malformed: they must be rejected
            // with an expected parse exception (never an OOM, hang, or unexpected type),
            // both contiguous and segmented.
            AssertExpectedParseFailure(seed.Data.ToArray());

            byte[] segmentedInput = seed.Data.ToArray();
            segmentedInput[ResponseParserFuzzTarget.FlagsOffset] |= ResponseParserFuzzTarget.SegmentedInputFlag;
            AssertExpectedParseFailure(segmentedInput);
        }
    }

    private static void AssertExpectedParseFailure(byte[] input)
    {
        try
        {
            ResponseParserFuzzTarget.ParseValidInput(input);
        }
        catch (MalformedProtocolDataException)
        {
            return;
        }
        catch (InsufficientDataException)
        {
            return;
        }

        throw new InvalidOperationException(
            "Regression corpus input parsed successfully but must fail with an expected parse exception.");
    }

    [Test]
    public void CheckedInCorpus_TruncationAndCorruptionRemainExpectedParseFailures()
    {
        foreach (ResponseParserCorpusSeed seed in ResponseParserCorpus.LoadEmbedded().Concat(ResponseParserCorpus.LoadEmbeddedRegressions()))
        {
            for (int length = ResponseParserFuzzTarget.HeaderLength; length < seed.Data.Length; length++)
            {
                RunContiguousAndSegmented(seed.Data.AsSpan(0, length).ToArray());
            }

            for (int index = ResponseParserFuzzTarget.HeaderLength; index < seed.Data.Length; index++)
            {
                byte[] corrupted = seed.Data.ToArray();
                corrupted[index] ^= 0xFF;
                RunContiguousAndSegmented(corrupted);
            }

            for (int index = ResponseParserFuzzTarget.HeaderLength;
                 index <= seed.Data.Length - sizeof(int);
                 index++)
            {
                byte[] hostileLength = seed.Data.ToArray();
                BinaryPrimitives.WriteInt32BigEndian(hostileLength.AsSpan(index), int.MaxValue);
                RunContiguousAndSegmented(hostileLength);
            }
        }
    }

    private static void RunContiguousAndSegmented(byte[] input)
    {
        KafkaProtocolFuzzTarget.Run(input);
        input[ResponseParserFuzzTarget.FlagsOffset] |= ResponseParserFuzzTarget.SegmentedInputFlag;
        KafkaProtocolFuzzTarget.Run(input);
    }

    private static IEnumerable<short> SupportedVersions(Type responseType)
    {
        short lowest = GetStaticProperty<short>(responseType, "LowestSupportedVersion");
        short highest = GetStaticProperty<short>(responseType, "HighestSupportedVersion");

        for (short version = lowest; version <= highest; version++)
        {
            yield return version;
        }
    }

    private static T GetStaticProperty<T>(Type type, string propertyName)
    {
        return (T)(type.GetProperty(propertyName)?.GetValue(null)
            ?? throw new InvalidOperationException($"{type.FullName} has no static {propertyName} property."));
    }
}
