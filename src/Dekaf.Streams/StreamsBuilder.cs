using Dekaf.Serialization;
using Dekaf.Streams.Internal;

namespace Dekaf.Streams;

/// <summary>Declares a stream-processing topology.</summary>
public sealed class StreamsBuilder
{
    private readonly List<GraphNode> _nodes = [];
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sourceTopics = new(StringComparer.Ordinal);

    // Sorted, so the order of the calls is not part of the topology the group compares.
    private readonly SortedDictionary<string, string> _internalTopicConfigs = new(StringComparer.Ordinal);
    private Func<ProcessingError, ErrorResponse>? _errorHandler;
    private bool _built;

    /// <summary>Creates a builder.</summary>
    /// <param name="applicationId">
    /// Identifies the application. It is the streams group id and the prefix of every internal topic.
    /// </param>
    public StreamsBuilder(string applicationId)
    {
        ValidateName(applicationId, "application id");
        ApplicationId = applicationId;
    }

    /// <summary>Gets the application id.</summary>
    public string ApplicationId
    {
        get;
    }

    /// <summary>Reads a topic as a stream of independent records.</summary>
    public IStream<TKey, TValue> Stream<TKey, TValue>(string topic, ISerde<TKey> keySerde, ISerde<TValue> valueSerde)
    {
        ArgumentNullException.ThrowIfNull(keySerde);
        ArgumentNullException.ThrowIfNull(valueSerde);
        RegisterSourceTopic(topic);
        SourceNode<TKey, TValue> node = Add(new SourceNode<TKey, TValue>(AutoName("source"), topic, keySerde, valueSerde, isRepartition: false));
        return new StreamImpl<TKey, TValue>(this, node, keySerde, valueSerde);
    }

    /// <summary>
    /// Reads a topic as a table: the latest value per key, kept in the store <paramref name="storeName"/>.
    /// A record with a null value deletes its key.
    /// </summary>
    /// <exception cref="TopologyException">
    /// The declaration is not valid, for example because a serde writes record headers, which a store cannot keep.
    /// </exception>
    public ITable<TKey, TValue> Table<TKey, TValue>(
        string topic,
        string storeName,
        ISerde<TKey> keySerde,
        ISerde<TValue> valueSerde)
    {
        ArgumentNullException.ThrowIfNull(keySerde);
        ArgumentNullException.ThrowIfNull(valueSerde);
        RegisterSourceTopic(topic);
        RegisterStore(storeName, keySerde, valueSerde);
        TableSourceNode<TKey, TValue> node = Add(new TableSourceNode<TKey, TValue>(AutoName("table-source"), topic, storeName, keySerde, valueSerde));
        return new TableImpl<TKey, TValue>(this, node, storeName, keySerde, valueSerde);
    }

    /// <summary>
    /// Sets the handler for records that fail to deserialize or process. Without one, a failure stops the task.
    /// </summary>
    /// <remarks>
    /// When an operator fails after earlier operators already forwarded output for the same record, that
    /// output is not withdrawn.
    /// <para>
    /// The records of a table's source topic are read again when the table is restored, so the handler is
    /// called again for a record that cannot be deserialized. A skipped record is left out of the table. It is
    /// not written to a dead-letter topic a second time.
    /// </para>
    /// </remarks>
    /// <exception cref="TopologyException">The topology is already built.</exception>
    public StreamsBuilder OnError(Func<ProcessingError, ErrorResponse> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ThrowIfBuilt();
        _errorHandler = handler;
        return this;
    }

    /// <summary>
    /// Sets a topic configuration, such as <c>message.timestamp.after.max.ms</c>, on every repartition and
    /// changelog topic the coordinator creates for this application. Setting a name again replaces its value.
    /// </summary>
    /// <remarks>
    /// The configuration is part of the topology. Kafka 4.4 does not let an existing group change its
    /// topology, so a setting cannot be added, changed or removed once the group exists.
    /// </remarks>
    /// <param name="name">The name of the topic configuration.</param>
    /// <param name="value">The value, as Kafka writes it.</param>
    /// <exception cref="TopologyException">
    /// The topology is already built, or <paramref name="name"/> is <c>cleanup.policy</c>, <c>retention.ms</c>
    /// or <c>retention.bytes</c>, which decide whether state and unprocessed records are kept.
    /// </exception>
    public StreamsBuilder WithInternalTopicConfig(string name, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        ThrowIfBuilt();
        if (name is "cleanup.policy" or "retention.ms" or "retention.bytes")
        {
            throw new TopologyException(
                $"The configuration '{name}' of internal topics cannot be set: Kafka could delete state or unprocessed records.");
        }

        _internalTopicConfigs[name] = value;
        return this;
    }

    /// <summary>Validates the declared graph and compiles it. The builder cannot be changed afterwards.</summary>
    public Topology Build()
    {
        if (_nodes.Count == 0)
        {
            throw new TopologyException("The topology has no sources.");
        }

        _built = true;
        return new Topology(ApplicationId, _nodes, _errorHandler, _internalTopicConfigs);
    }

    internal TNode Add<TNode>(TNode node) where TNode : GraphNode
    {
        ThrowIfBuilt();
        node.Id = _nodes.Count;
        _nodes.Add(node);
        return node;
    }

    internal string AutoName(string kind)
    {
        return $"{kind}-{_nodes.Count}";
    }

    /// <summary>Reserves a user-supplied operator or store name.</summary>
    internal string RegisterName(string name)
    {
        ValidateName(name, "name");
        if (!_names.Add(name))
        {
            throw new TopologyException($"The name '{name}' is used more than once. Operator and store names must be unique.");
        }

        return name;
    }

    /// <summary>Reserves the name of a store and checks that the store can use its serdes.</summary>
    internal string RegisterStore<TKey, TValue>(string name, ISerde<TKey> keySerde, ISerde<TValue> valueSerde)
    {
        RegisterName(name);
        StoreDefinition.ThrowIfWritesHeaders(name, keySerde, valueSerde);
        return name;
    }

    private void ThrowIfBuilt()
    {
        if (_built)
        {
            throw new TopologyException("The topology is already built.");
        }
    }

    private void RegisterSourceTopic(string topic)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        if (!_sourceTopics.Add(topic))
        {
            throw new TopologyException($"Topic '{topic}' is already read by this topology. Read it once and reuse the stream or table.");
        }
    }

    // Names become part of topic names, so they follow Kafka's topic character set. They also name state
    // directories, where "." and ".." would be another directory.
    private static void ValidateName(string name, string what)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name is "." or "..")
        {
            throw new TopologyException($"The {what} cannot be '{name}'.");
        }

        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                throw new TopologyException($"The {what} '{name}' may only contain ASCII letters, digits, '.', '_' and '-'.");
            }
        }
    }
}
