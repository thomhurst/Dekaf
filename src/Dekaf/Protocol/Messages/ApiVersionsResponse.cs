namespace Dekaf.Protocol.Messages;

/// <summary>
/// ApiVersions response (API key 18).
/// Contains the API versions supported by the broker.
/// </summary>
public sealed class ApiVersionsResponse : IKafkaResponse
{
    // Kafka API keys occupy an Int16 domain. Feature counts are cluster-level and
    // capped far above any practical broker response to bound frame-valid amplification.
    internal const int MaxApiKeyCount = 65_536;
    internal const int MaxFeatureCount = 100_000;

    public static ApiKey ApiKey => ApiKey.ApiVersions;
    public static short LowestSupportedVersion => 0;
    public static short HighestSupportedVersion => 5;

    public required ErrorCode ErrorCode
    {
        get; init;
    }
    public required IReadOnlyList<ApiVersion> ApiKeys
    {
        get; init;
    }
    public int ThrottleTimeMs
    {
        get; init;
    }

    /// <summary>
    /// Features supported by the broker (v3+).
    /// </summary>
    public IReadOnlyList<SupportedFeature>? SupportedFeatures
    {
        get; init;
    }

    /// <summary>
    /// The monotonically increasing epoch for finalized features (v3+).
    /// </summary>
    public long FinalizedFeaturesEpoch
    {
        get; init;
    } = -1;

    /// <summary>
    /// Finalized features (v3+).
    /// </summary>
    public IReadOnlyList<FinalizedFeature>? FinalizedFeatures
    {
        get; init;
    }

    /// <summary>
    /// Whether ZK migration is ready (v3+).
    /// </summary>
    public bool ZkMigrationReady
    {
        get; init;
    }

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        var errorCode = (ErrorCode)reader.ReadInt16();
        // KIP-511 is the one Kafka response allowed to use a different schema than
        // the request: an unsupported ApiVersions request is always answered as v0.
        short wireVersion = errorCode == ErrorCode.UnsupportedVersion ? (short)0 : version;
        bool flexible = wireVersion >= 3;

        ApiVersion[] apiKeys = flexible
            ? reader.ReadCompactArray(
                static (ref KafkaProtocolReader r) => ReadApiVersion(ref r, flexible: true),
                minElementSize: 7,
                maxCount: MaxApiKeyCount)
            : reader.ReadArray(
                static (ref KafkaProtocolReader r) => ReadApiVersion(ref r, flexible: false),
                minElementSize: 6,
                maxCount: MaxApiKeyCount);

        int throttleTimeMs = wireVersion >= 1 ? reader.ReadInt32() : 0;

        IReadOnlyList<SupportedFeature>? supportedFeatures = null;
        long finalizedFeaturesEpoch = -1L;
        IReadOnlyList<FinalizedFeature>? finalizedFeatures = null;
        bool zkMigrationReady = false;

        if (flexible)
        {
            int numTaggedFields = reader.ReadUnsignedVarInt();
            for (int i = 0; i < numTaggedFields; i++)
            {
                int tag = reader.ReadUnsignedVarInt();
                int size = reader.ReadUnsignedVarInt();
                switch (tag)
                {
                    case 0:
                        supportedFeatures = reader.ReadCompactArray(
                            static (ref KafkaProtocolReader r) => ReadSupportedFeature(ref r),
                            minElementSize: 6,
                            maxCount: MaxFeatureCount);
                        break;
                    case 1:
                        finalizedFeaturesEpoch = reader.ReadInt64();
                        break;
                    case 2:
                        finalizedFeatures = reader.ReadCompactArray(
                            static (ref KafkaProtocolReader r) => ReadFinalizedFeature(ref r),
                            minElementSize: 6,
                            maxCount: MaxFeatureCount);
                        break;
                    case 3:
                        zkMigrationReady = reader.ReadUInt8() != 0;
                        break;
                    default:
                        reader.Skip(size);
                        break;
                }
            }
        }

        return new ApiVersionsResponse
        {
            ErrorCode = errorCode,
            ApiKeys = apiKeys,
            ThrottleTimeMs = throttleTimeMs,
            SupportedFeatures = supportedFeatures,
            FinalizedFeaturesEpoch = finalizedFeaturesEpoch,
            FinalizedFeatures = finalizedFeatures,
            ZkMigrationReady = zkMigrationReady
        };
    }

    private static ApiVersion ReadApiVersion(ref KafkaProtocolReader reader, bool flexible)
    {
        var apiKey = (ApiKey)reader.ReadInt16();
        short minVersion = reader.ReadInt16();
        short maxVersion = reader.ReadInt16();
        if (flexible)
        {
            reader.SkipTaggedFields();
        }

        return new ApiVersion(apiKey, minVersion, maxVersion);
    }

    private static SupportedFeature ReadSupportedFeature(ref KafkaProtocolReader reader)
    {
        string name = reader.ReadCompactNonNullableString();
        short minVersion = reader.ReadInt16();
        short maxVersion = reader.ReadInt16();
        reader.SkipTaggedFields();
        return new SupportedFeature(name, minVersion, maxVersion);
    }

    private static FinalizedFeature ReadFinalizedFeature(ref KafkaProtocolReader reader)
    {
        string name = reader.ReadCompactNonNullableString();
        short maxVersionLevel = reader.ReadInt16();
        short minVersionLevel = reader.ReadInt16();
        reader.SkipTaggedFields();
        return new FinalizedFeature(name, maxVersionLevel, minVersionLevel);
    }
}

/// <summary>
/// Represents an API version range supported by the broker.
/// </summary>
public readonly record struct ApiVersion(ApiKey ApiKey, short MinVersion, short MaxVersion);

/// <summary>
/// Represents a feature supported by the broker.
/// </summary>
public readonly record struct SupportedFeature(string Name, short MinVersion, short MaxVersion);

/// <summary>
/// Represents a finalized feature.
/// </summary>
public readonly record struct FinalizedFeature(string Name, short MaxVersionLevel, short MinVersionLevel);
