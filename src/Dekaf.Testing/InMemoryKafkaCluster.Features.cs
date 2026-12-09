using Dekaf.Admin;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private readonly Dictionary<string, FeatureVersionRange> _finalizedFeatures = new(StringComparer.Ordinal);
    private long _finalizedFeaturesEpoch = -1;

    internal FeatureMetadata DescribeFeatures(IReadOnlyDictionary<string, FeatureVersionRange> supportedFeatures)
    {
        lock (_gate)
        {
            return new FeatureMetadata
            {
                FinalizedFeaturesEpoch = _finalizedFeaturesEpoch,
                SupportedFeatures = new Dictionary<string, FeatureVersionRange>(
                    supportedFeatures,
                    StringComparer.Ordinal),
                FinalizedFeatures = new Dictionary<string, FeatureVersionRange>(
                    _finalizedFeatures,
                    StringComparer.Ordinal)
            };
        }
    }

    internal void UpdateFinalizedFeatures(ReadOnlySpan<KeyValuePair<string, FeatureUpdate>> updates)
    {
        lock (_gate)
        {
            foreach (KeyValuePair<string, FeatureUpdate> update in updates)
            {
                _finalizedFeatures[update.Key] = new FeatureVersionRange(
                    update.Value.MaxVersionLevel,
                    update.Value.MaxVersionLevel);
            }

            _finalizedFeaturesEpoch++;
        }
    }
}
