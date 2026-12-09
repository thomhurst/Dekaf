using System.Collections.ObjectModel;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    internal IReadOnlyList<ConfigEntry> DescribeConfigs(ConfigResource resource)
    {
        if (resource.Type != ConfigResourceType.Topic)
        {
            return DescribeShareIsolation(resource);
        }

        lock (_gate)
        {
            if (!_topics.TryGetValue(resource.Name, out TopicState? topic))
            {
                throw new KafkaException(ErrorCode.UnknownTopicOrPartition, $"Topic '{resource.Name}' does not exist.");
            }

            var entries = new ConfigEntry[topic.Configs.Count];
            int index = 0;
            foreach (KeyValuePair<string, string> config in topic.Configs)
            {
                entries[index++] = new ConfigEntry
                {
                    Name = config.Key,
                    Value = config.Value,
                    Source = ConfigSource.DynamicTopicConfig
                };
            }

            return entries;
        }
    }

    internal (ErrorCode Error, string? Reason) ReplaceConfigs(ConfigResource resource, IReadOnlyList<ConfigAlter> changes, bool validateOnly)
    {
        if (resource.Type != ConfigResourceType.Topic)
        {
            return (AlterShareIsolation(resource, changes, replace: true, validateOnly), null);
        }

        // Replacement removes omitted overrides; null values also reset an override.
        var proposed = new Dictionary<string, string>(changes.Count, StringComparer.Ordinal);
        foreach (ConfigAlter change in changes)
        {
            if (change.Value is { } value)
            {
                proposed[change.Name] = value;
            }
        }

        return CommitTopicConfigs(resource.Name, existing => proposed, validateOnly);
    }

    /// <summary>
    /// Replaces a topic's overrides with the ones that <paramref name="propose"/> derives from them, after
    /// checking them as Kafka does: the configurations first, then that the topic exists.
    /// </summary>
    private (ErrorCode Error, string? Reason) CommitTopicConfigs(
        string topicName, Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> propose, bool validateOnly)
    {
        lock (_gate)
        {
            _topics.TryGetValue(topicName, out TopicState? topic);
            IReadOnlyDictionary<string, string> existing = topic is null ? ReadOnlyDictionary<string, string>.Empty : topic.Configs;
            IReadOnlyDictionary<string, string> proposed = propose(existing);
            if (InMemoryTopicConfigValidator.Validate(existing, proposed) is { } reason)
            {
                return (ErrorCode.InvalidConfig, reason);
            }

            if (topic is null)
            {
                return (ErrorCode.UnknownTopicOrPartition, null);
            }

            if (!validateOnly)
            {
                topic.Configs.Clear();
                foreach (KeyValuePair<string, string> config in proposed)
                {
                    topic.Configs[config.Key] = config.Value;
                }
            }

            return (ErrorCode.None, null);
        }
    }
}
