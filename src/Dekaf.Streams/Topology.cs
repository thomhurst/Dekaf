using System.Text;
using Dekaf.Admin;
using Dekaf.Streams.Internal;

namespace Dekaf.Streams;

/// <summary>A compiled, immutable topology.</summary>
public sealed class Topology
{
    // Part of the topology that existing groups were created with, so it cannot change.
    private const long WindowChangelogAdditionalRetentionMs = 24 * 60 * 60 * 1000;

    private readonly List<GraphNode> _nodes;
    private readonly List<List<string>> _copartitionGroups = [];
    private readonly Dictionary<string, int> _subtopologyBySourceTopic = new(StringComparer.Ordinal);
    private readonly HashSet<string> _repartitionTopics = new(StringComparer.Ordinal);
    private readonly StreamsGroupKeyValue[] _internalTopicConfigs;

    internal Topology(
        string applicationId,
        List<GraphNode> nodes,
        Func<ProcessingError, ErrorResponse>? errorHandler,
        IEnumerable<KeyValuePair<string, string>> internalTopicConfigs)
    {
        _internalTopicConfigs = [.. internalTopicConfigs.Select(static config => Config(config.Key, config.Value))];
        ApplicationId = applicationId;
        ErrorHandler = errorHandler;
        _nodes = nodes;

        List<List<GraphNode>> nodesBySubtopology = AssignSubtopologies(nodes);
        NodesBySubtopology = nodesBySubtopology;

        var descriptions = new SubtopologyDescription[nodesBySubtopology.Count];
        for (int i = 0; i < descriptions.Length; i++)
        {
            descriptions[i] = DescribeSubtopology(i, nodesBySubtopology[i]);
            foreach (GraphNode node in nodesBySubtopology[i])
            {
                if (node.SourceTopic is { } topic)
                {
                    _subtopologyBySourceTopic.Add(topic, i);
                    if (node.IsRepartition)
                    {
                        _repartitionTopics.Add(topic);
                    }
                }
            }
        }

        Subtopologies = descriptions;
        CollectCopartitionGroups();
    }

    /// <summary>Gets the application id.</summary>
    public string ApplicationId
    {
        get;
    }

    /// <summary>Gets the subtopologies in id order. Each one runs as one task per input partition.</summary>
    public IReadOnlyList<SubtopologyDescription> Subtopologies
    {
        get;
    }

    internal Func<ProcessingError, ErrorResponse>? ErrorHandler
    {
        get;
    }

    internal IReadOnlyList<IReadOnlyList<GraphNode>> NodesBySubtopology
    {
        get;
    }

    internal bool HasWindowStores => _nodes.Exists(static node => node.Stores.Exists(static store => store.WindowDurationMs > 0));

    /// <summary>Whether <paramref name="topic"/> is an internal repartition topic of this topology.</summary>
    internal bool IsRepartitionTopic(string topic)
    {
        return _repartitionTopics.Contains(topic);
    }

    /// <summary>Returns the index of the subtopology that reads <paramref name="topic"/>, or -1.</summary>
    internal int SubtopologyOfSourceTopic(string topic)
    {
        return _subtopologyBySourceTopic.GetValueOrDefault(topic, -1);
    }

    /// <summary>
    /// Returns the topology in the form a streams group member sends to the coordinator when it joins,
    /// including the processing-graph description.
    /// </summary>
    public StreamsGroupTopology ToStreamsGroupTopology()
    {
        return ToStreamsGroupTopology(earlierWindowChangelogs: false);
    }

    /// <param name="earlierWindowChangelogs">
    /// Describes the changelogs of window stores as versions did that let Kafka delete their records by age.
    /// A group created by one of them accepts no other topology.
    /// </param>
    internal StreamsGroupTopology ToStreamsGroupTopology(bool earlierWindowChangelogs)
    {
        var subtopologies = new StreamsGroupSubtopology[Subtopologies.Count];
        var described = new StreamsGroupTopologyDescriptionSubtopology[Subtopologies.Count];
        for (int i = 0; i < subtopologies.Length; i++)
        {
            SubtopologyDescription description = Subtopologies[i];
            IReadOnlyList<GraphNode> nodes = NodesBySubtopology[i];

            var changelogs = new List<StreamsGroupTopicInfo>();
            var graph = new List<StreamsGroupTopologyNode>(nodes.Count);
            foreach (GraphNode node in nodes)
            {
                foreach (StoreInfo store in node.Stores)
                {
                    if (store.ChangelogTopic is { } changelog)
                    {
                        changelogs.Add(ChangelogTopic(changelog, store.WindowDurationMs, earlierWindowChangelogs));
                    }
                }

                graph.Add(new StreamsGroupTopologyNode
                {
                    Name = node.Name,
                    NodeType = node.Kind switch
                    {
                        NodeKind.Source => StreamsGroupTopologyNodeType.Source,
                        NodeKind.Sink => StreamsGroupTopologyNodeType.Sink,
                        _ => StreamsGroupTopologyNodeType.Processor
                    },
                    SourceTopics = node.SourceTopic is { } source ? [source] : [],
                    SinkTopic = node.SinkTopic,
                    Stores = node.Stores.ConvertAll(static store => store.Name),
                    Successors = node.Children.ConvertAll(static child => child.Name)
                });
            }

            subtopologies[i] = new StreamsGroupSubtopology
            {
                SubtopologyId = description.Id,
                SourceTopics = description.SourceTopics,
                SourceTopicRegex = [],
                StateChangelogTopics = changelogs,
                RepartitionSinkTopics = description.RepartitionSinkTopics,
                RepartitionSourceTopics = description.RepartitionSourceTopics.Select(RepartitionTopic).ToArray(),
                CopartitionGroups = CopartitionGroupsOf(description)
            };
            described[i] = new StreamsGroupTopologyDescriptionSubtopology { SubtopologyId = description.Id, Nodes = graph };
        }

        return new StreamsGroupTopology
        {
            Epoch = 0,
            Subtopologies = subtopologies,
            Description = new StreamsGroupTopologyDescription { Subtopologies = described, GlobalStores = [] }
        };
    }

    /// <summary>Returns a readable listing of subtopologies, nodes, topics and stores.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        for (int i = 0; i < Subtopologies.Count; i++)
        {
            text.Append("Subtopology ").AppendLine(Subtopologies[i].Id);
            foreach (GraphNode node in NodesBySubtopology[i])
            {
                text.Append("  ").Append(node.Kind).Append(' ').Append(node.Name);
                if ((node.SourceTopic ?? node.SinkTopic) is { } topic)
                {
                    text.Append(" (topic: ").Append(topic).Append(')');
                }

                if (node.Stores.Count > 0)
                {
                    text.Append(" (stores: ").AppendJoin(", ", node.Stores.Select(static store => store.Name)).Append(')');
                }

                if (node.Children.Count > 0)
                {
                    text.Append(" --> ").AppendJoin(", ", node.Children.Select(static child => child.Name));
                }

                text.AppendLine();
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Groups nodes into subtopologies: nodes connected by an edge or a store dependency run together.
    /// A repartition topic is not an edge, so it separates two subtopologies.
    /// </summary>
    private static List<List<GraphNode>> AssignSubtopologies(List<GraphNode> nodes)
    {
        int[] root = new int[nodes.Count];
        for (int i = 0; i < root.Length; i++)
        {
            root[i] = i;
        }

        int Find(int id)
        {
            while (root[id] != id)
            {
                id = root[id] = root[root[id]];
            }

            return id;
        }

        // The smaller id wins, so a subtopology is identified by its first declared node.
        void Union(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a != b)
            {
                root[Math.Max(a, b)] = Math.Min(a, b);
            }
        }

        foreach (GraphNode node in nodes)
        {
            foreach (GraphNode parent in node.Parents)
            {
                Union(node.Id, parent.Id);
            }

            foreach (GraphNode dependency in node.Dependencies)
            {
                Union(node.Id, dependency.Id);
            }
        }

        var result = new List<List<GraphNode>>();
        var indexByRoot = new Dictionary<int, int>();
        foreach (GraphNode node in nodes)
        {
            int nodeRoot = Find(node.Id);
            if (!indexByRoot.TryGetValue(nodeRoot, out int index))
            {
                index = result.Count;
                indexByRoot.Add(nodeRoot, index);
                result.Add([]);
            }

            node.Subtopology = index;
            result[index].Add(node);
        }

        return result;
    }

    private static SubtopologyDescription DescribeSubtopology(int index, List<GraphNode> nodes)
    {
        var sourceTopics = new List<string>();
        var repartitionSources = new List<string>();
        var repartitionSinks = new List<string>();
        var sinkTopics = new List<string>();
        var changelogs = new List<string>();
        var stores = new List<string>();
        foreach (GraphNode node in nodes)
        {
            if (node.SourceTopic is { } source)
            {
                (node.IsRepartition ? repartitionSources : sourceTopics).Add(source);
            }

            if (node.SinkTopic is { } sink)
            {
                (node.IsRepartition ? repartitionSinks : sinkTopics).Add(sink);
            }

            foreach (StoreInfo store in node.Stores)
            {
                stores.Add(store.Name);
                if (store.ChangelogTopic is { } changelog)
                {
                    changelogs.Add(changelog);
                }
            }
        }

        return new SubtopologyDescription
        {
            Id = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SourceTopics = sourceTopics,
            RepartitionSourceTopics = repartitionSources,
            RepartitionSinkTopics = repartitionSinks,
            SinkTopics = sinkTopics,
            ChangelogTopics = changelogs,
            StateStores = stores
        };
    }

    /// <summary>
    /// A join needs its stream and its table to have the same partition count, and so does a merge: a task
    /// reads its partition number from every source topic of its subtopology, and records of one key must
    /// meet in one task for a keyed operator after the merge to see them all. The coordinator enforces
    /// the groups and assigns nothing while the counts differ.
    /// </summary>
    private void CollectCopartitionGroups()
    {
        foreach (GraphNode node in _nodes)
        {
            if (node.Dependencies.Count == 0 && node.Parents.Count < 2)
            {
                continue;
            }

            var topics = new List<string>();
            AddSourceTopics(node, topics);
            foreach (GraphNode dependency in node.Dependencies)
            {
                AddSourceTopics(dependency, topics);
            }

            _copartitionGroups.Add(topics);
        }
    }

    private static void AddSourceTopics(GraphNode node, List<string> topics)
    {
        if (node.SourceTopic is { } topic)
        {
            if (!topics.Contains(topic))
            {
                topics.Add(topic);
            }

            return;
        }

        foreach (GraphNode parent in node.Parents)
        {
            AddSourceTopics(parent, topics);
        }
    }

    private StreamsGroupCopartitionGroup[] CopartitionGroupsOf(SubtopologyDescription description)
    {
        var groups = new List<StreamsGroupCopartitionGroup>();
        foreach (List<string> topics in _copartitionGroups)
        {
            var sources = new List<short>();
            var repartitionSources = new List<short>();
            foreach (string topic in topics)
            {
                int index = IndexOf(description.SourceTopics, topic);
                if (index >= 0)
                {
                    sources.Add((short)index);
                }
                else if ((index = IndexOf(description.RepartitionSourceTopics, topic)) >= 0)
                {
                    repartitionSources.Add((short)index);
                }
            }

            if (sources.Count + repartitionSources.Count > 1)
            {
                groups.Add(new StreamsGroupCopartitionGroup
                {
                    SourceTopics = sources,
                    SourceTopicRegex = [],
                    RepartitionSourceTopics = repartitionSources
                });
            }
        }

        return [.. groups];
    }

    private static int IndexOf(IReadOnlyList<string> topics, string topic)
    {
        for (int i = 0; i < topics.Count; i++)
        {
            if (topics[i] == topic)
            {
                return i;
            }
        }

        return -1;
    }

    // Partition count and replication factor stay unset: the coordinator derives the count from the
    // source topics and uses the broker's default replication factor.
    //
    // A changelog is only compacted. Kafka deletes by age against the current time, while a window closes by
    // the timestamps of its input, so no retention is long enough for a window that is still open. A window
    // store writes a delete for each entry of a closed window, which is what keeps its changelog small.
    //
    // A window changelog still has a retention. Kafka does not apply it to a topic that is only compacted, but
    // the group compares it, and so rejects an application whose windows no longer match the stored state.
    private StreamsGroupTopicInfo ChangelogTopic(string name, long windowDurationMs, bool earlierWindowChangelogs)
    {
        return new()
        {
            Name = name,
            TopicConfigs = windowDurationMs == 0
                ? [Config("cleanup.policy", "compact"), .. _internalTopicConfigs]
                :
                [
                    Config("cleanup.policy", earlierWindowChangelogs ? "compact,delete" : "compact"),
                    Config("retention.ms", (windowDurationMs + WindowChangelogAdditionalRetentionMs)
                        .ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    .. _internalTopicConfigs
                ]
        };
    }

    // Repartition records are deleted once consumed, never by age.
    private StreamsGroupTopicInfo RepartitionTopic(string name)
    {
        return new()
        {
            Name = name,
            TopicConfigs = [Config("cleanup.policy", "delete"), Config("retention.ms", "-1"), .. _internalTopicConfigs]
        };
    }

    private static StreamsGroupKeyValue Config(string key, string value)
    {
        return new()
        {
            Key = key,
            Value = value
        };
    }
}

/// <summary>The topics and stores of one subtopology.</summary>
public sealed class SubtopologyDescription
{
    /// <summary>Gets the subtopology id.</summary>
    public required string Id
    {
        get; init;
    }

    /// <summary>Gets the topics the subtopology reads, excluding internal repartition topics.</summary>
    public required IReadOnlyList<string> SourceTopics
    {
        get; init;
    }

    /// <summary>Gets the internal repartition topics the subtopology reads.</summary>
    public required IReadOnlyList<string> RepartitionSourceTopics
    {
        get; init;
    }

    /// <summary>Gets the internal repartition topics the subtopology writes.</summary>
    public required IReadOnlyList<string> RepartitionSinkTopics
    {
        get; init;
    }

    /// <summary>Gets the topics the subtopology writes, excluding internal topics.</summary>
    public required IReadOnlyList<string> SinkTopics
    {
        get; init;
    }

    /// <summary>Gets the internal changelog topics of the subtopology's stores.</summary>
    public required IReadOnlyList<string> ChangelogTopics
    {
        get; init;
    }

    /// <summary>Gets the names of the subtopology's state stores.</summary>
    public required IReadOnlyList<string> StateStores
    {
        get; init;
    }
}
