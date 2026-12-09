using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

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

    /// <summary>
    /// Applies all updates, or none when one is rejected, as a KRaft controller does.
    /// </summary>
    internal void UpdateFinalizedFeatures(
        ReadOnlySpan<KeyValuePair<string, FeatureUpdate>> updates,
        IReadOnlyDictionary<string, FeatureVersionRange> supportedFeatures,
        bool validateOnly)
    {
        lock (_gate)
        {
            foreach (KeyValuePair<string, FeatureUpdate> update in updates)
            {
                if (GetFeatureUpdateErrorUnderLock(update.Key, update.Value, supportedFeatures) is { } reason)
                {
                    throw KafkaException.FromErrorCode(
                        ErrorCode.InvalidUpdateVersion,
                        "The update failed for all features since the following feature had an error: " +
                        $"Invalid update version {update.Value.MaxVersionLevel} for feature {update.Key}. {reason}");
                }
            }

            if (validateOnly)
            {
                return;
            }

            foreach (KeyValuePair<string, FeatureUpdate> update in updates)
            {
                short level = update.Value.MaxVersionLevel;
                if (level == 0)
                {
                    // Level 0 disables a feature, so it is no longer finalized.
                    _finalizedFeatures.Remove(update.Key);
                }
                else
                {
                    _finalizedFeatures[update.Key] = new FeatureVersionRange(level, level);
                }
            }

            _finalizedFeaturesEpoch++;
        }
    }

    private string? GetFeatureUpdateErrorUnderLock(
        string feature,
        FeatureUpdate update,
        IReadOnlyDictionary<string, FeatureVersionRange> supportedFeatures)
    {
        short level = update.MaxVersionLevel;
        if (level < 0)
        {
            return "A feature version cannot be less than 0.";
        }

        if (!supportedFeatures.TryGetValue(feature, out FeatureVersionRange supported))
        {
            return $"The cluster does not support this feature. Add it to {nameof(InMemoryKafkaClusterOptions)}." +
                $"{nameof(InMemoryKafkaClusterOptions.SupportedFeatures)} to update it.";
        }

        if (level < supported.MinVersion || level > supported.MaxVersion)
        {
            return $"The cluster only supports versions {supported.MinVersion}-{supported.MaxVersion}.";
        }

        // A feature that is not finalized has level 0.
        short current = _finalizedFeatures.TryGetValue(feature, out FeatureVersionRange finalized)
            ? finalized.MaxVersion
            : (short)0;
        bool isUpgrade = update.UpgradeType == FeatureUpgradeType.Upgrade;
        if (level < current && isUpgrade)
        {
            return "Can't downgrade the version of this feature without setting the upgrade type to either safe or unsafe downgrade.";
        }

        return level > current && !isUpgrade ? "Can't downgrade to a newer version." : null;
    }
}
