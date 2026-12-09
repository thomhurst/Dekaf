using System.Globalization;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    /// <summary>The node ID of the only broker, which is also the controller.</summary>
    internal const int BrokerId = 0;

    // Client metrics configuration is a type that a broker accepts, but the cluster stores none.
    private static readonly ConfigResourceType[] s_listableConfigResourceTypes =
    [
        ConfigResourceType.Group,
        ConfigResourceType.ClientMetrics,
        ConfigResourceType.BrokerLogger,
        ConfigResourceType.Broker,
        ConfigResourceType.Topic
    ];

    /// <summary>
    /// Lists the resources of the requested types, or of every type when <paramref name="types"/> is empty.
    /// Like a broker, it lists every topic, but only the groups that have a stored setting.
    /// </summary>
    internal IReadOnlyList<ConfigResourceListing> ListConfigResources(IReadOnlyCollection<ConfigResourceType> types)
    {
        foreach (ConfigResourceType type in types)
        {
            if (!s_listableConfigResourceTypes.Contains(type))
            {
                throw KafkaException.FromErrorCode(
                    ErrorCode.UnsupportedVersion,
                    $"ListConfigResources failed: {ErrorCode.UnsupportedVersion}");
            }
        }

        var resources = new List<ConfigResourceListing>();
        lock (_gate)
        {
            foreach (ConfigResourceType type in s_listableConfigResourceTypes)
            {
                if (types.Count > 0 && !types.Contains(type))
                {
                    continue;
                }

                IEnumerable<string> names = type switch
                {
                    ConfigResourceType.Topic => _topics.Keys.Order(StringComparer.Ordinal),
                    ConfigResourceType.Group => _shareIsolationLevels.Keys.Order(StringComparer.Ordinal),
                    ConfigResourceType.Broker or ConfigResourceType.BrokerLogger =>
                        [BrokerId.ToString(CultureInfo.InvariantCulture)],
                    _ => []
                };

                foreach (string name in names)
                {
                    resources.Add(new ConfigResourceListing { Name = name, Type = type });
                }
            }
        }

        return resources;
    }
}
