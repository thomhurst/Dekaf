using Dekaf.Serialization;

namespace Dekaf.Streams.Internal;

/// <summary>Receives every record a task produces: sink output, repartition records and changelog writes.</summary>
internal interface IRecordCollector
{
    /// <summary>Provides empty headers for one output record. A collector that retains records gives each its own collection.</summary>
    Headers GetWritableHeaders()
    {
        return new Headers();
    }

    /// <param name="partition">The target partition, or -1 to partition by key.</param>
    void Send(
        string topic,
        int partition,
        ReadOnlySpan<byte> key,
        bool keyIsNull,
        ReadOnlySpan<byte> value,
        bool valueIsNull,
        long timestamp,
        Headers? headers);
}

/// <summary>A consumed record before deserialization.</summary>
/// <param name="headers">The headers given to serdes and processors, which can change them.</param>
/// <param name="consumedHeaders">
/// The headers as consumed, which a dead-letter record is written with. They must not share storage with
/// <paramref name="headers"/> and are only read while the record is processed.
/// </param>
internal readonly struct RawRecord(
    ReadOnlyMemory<byte> key,
    bool keyIsNull,
    ReadOnlyMemory<byte> value,
    bool valueIsNull,
    long timestamp,
    long offset,
    Headers? headers,
    ReadOnlyMemory<Header> consumedHeaders = default)
{
    public ReadOnlyMemory<byte> Key
    {
        get;
    } = key;

    public bool KeyIsNull
    {
        get;
    } = keyIsNull;

    public ReadOnlyMemory<byte> Value
    {
        get;
    } = value;

    public bool ValueIsNull
    {
        get;
    } = valueIsNull;

    public long Timestamp
    {
        get;
    } = timestamp;

    public long Offset
    {
        get;
    } = offset;

    public Headers? Headers
    {
        get;
    } = headers;

    public ReadOnlyMemory<Header> ConsumedHeaders
    {
        get;
    } = consumedHeaders;

    /// <summary>
    /// Copies headers whose values point into a fetch buffer. The buffer is reused once the batch is done, while
    /// a record forwarded to a sink is read by the producer later. Records without headers allocate nothing.
    /// </summary>
    public static Headers? CopyHeaders(ReadOnlyMemory<Header> headers)
    {
        if (headers.IsEmpty)
        {
            return null;
        }

        var copy = new Headers(headers.Length);
        foreach (ref readonly Header header in headers.Span)
        {
            copy.Add(header.Key, header.IsValueNull ? null : header.Value.ToArray());
        }

        return copy;
    }
}

internal interface ISourceProcessor
{
    void Process(in RawRecord record);
}

/// <summary>State shared by the nodes and stores of one task.</summary>
internal sealed class TaskContext(
    string applicationId,
    string subtopologyId,
    int partition,
    IRecordCollector collector,
    CancellationToken stopping)
{
    public SerdePreparation Preparation
    {
        get;
    } = new(stopping);

    public string ApplicationId
    {
        get;
    } = applicationId;

    public string SubtopologyId
    {
        get;
    } = subtopologyId;

    public int Partition
    {
        get;
    } = partition;

    public IRecordCollector Collector
    {
        get;
    } = collector;

    /// <summary>Timestamp of the record being processed; changelog writes carry it.</summary>
    public long Timestamp
    {
        get; set;
    }

    /// <summary>Records skipped by an operator, for example for a null key, a null aggregated value or a closed window.</summary>
    public long DroppedRecords
    {
        get; set;
    }
}

/// <summary>Builds the runtime nodes and stores of one task from the topology graph.</summary>
internal sealed class TaskBuilder(TaskContext context, IStateStoreEngine engine, string? stateDirectory)
{
    private readonly Dictionary<GraphNode, object> _built = [];

    public TaskContext Context
    {
        get;
    } = context;

    public Dictionary<string, object> Stores
    {
        get;
    } = [];

    public Dictionary<string, IRestorableStore> RestoreTargets
    {
        get;
    } = [];

    public List<IDisposable> Disposables
    {
        get;
    } = [];

    public bool TryGetBuilt<T>(GraphNode node, out T built) where T : class
    {
        if (_built.TryGetValue(node, out object? value))
        {
            built = (T)value;
            return true;
        }

        built = null!;
        return false;
    }

    public void SetBuilt(GraphNode node, object built)
    {
        _built.Add(node, built);
    }

    /// <param name="changelogTopic">Topic that receives every write, or null when writes are not logged.</param>
    /// <param name="restoreTopic">Topic the store is rebuilt from, or null when it is not restorable.</param>
    public KeyValueStore<TKey, TValue> AddKeyValueStore<TKey, TValue>(
        string name,
        ISerde<TKey> keySerde,
        ISerde<TValue> valueSerde,
        string? changelogTopic,
        string? restoreTopic)
    {
        IKeyValueBytesStore bytes = engine.CreateKeyValueStore(StoreContext(name));
        var store = new KeyValueStore<TKey, TValue>(name, bytes, keySerde, valueSerde, Context, changelogTopic, restoreTopic);
        Register(name, store, bytes, restoreTopic);
        return store;
    }

    public WindowStore<TKey, TValue> AddWindowStore<TKey, TValue>(
        string name,
        ISerde<TKey> keySerde,
        ISerde<TValue> valueSerde,
        string changelogTopic)
    {
        IWindowBytesStore bytes = engine.CreateWindowStore(StoreContext(name));
        var store = new WindowStore<TKey, TValue>(bytes, keySerde, valueSerde, Context, changelogTopic);
        Register(name, store, bytes, changelogTopic);
        return store;
    }

    public KeyValueStore<TKey, TValue> GetKeyValueStore<TKey, TValue>(string name)
    {
        if (!Stores.TryGetValue(name, out object? store))
        {
            throw new StreamsException($"State store '{name}' does not exist in subtopology {Context.SubtopologyId}.");
        }

        return store as KeyValueStore<TKey, TValue>
            ?? throw new StreamsException(
                $"State store '{name}' is not a key-value store of <{typeof(TKey).Name}, {typeof(TValue).Name}>.");
    }

    private StateStoreContext StoreContext(string name)
    {
        return new(
            Context.ApplicationId,
            name,
            Context.SubtopologyId,
            Context.Partition,
            stateDirectory is null ? null : Path.Combine(stateDirectory, name));
    }

    private void Register(string name, IRestorableStore store, IDisposable bytes, string? restoreTopic)
    {
        Stores.Add(name, store);
        Disposables.Add(bytes);
        if (restoreTopic is not null)
        {
            RestoreTargets.Add(restoreTopic, store);
        }
    }
}

/// <summary>
/// Runs one subtopology for one partition. Not thread-safe: a task is driven by a single lane.
/// </summary>
internal sealed class StreamTask : IDisposable
{
    private readonly Dictionary<string, ISourceProcessor> _sources = [];
    private readonly Dictionary<string, object> _stores;
    private readonly Dictionary<string, IRestorableStore> _restoreTargets;
    private readonly List<IDisposable> _disposables;
    private readonly Func<ProcessingError, ErrorResponse>? _errorHandler;
    private readonly TaskContext _context;

    public StreamTask(
        Topology topology,
        int subtopology,
        int partition,
        IRecordCollector collector,
        IStateStoreEngine? engine = null,
        string? stateDirectory = null,
        CancellationToken stopping = default)
    {
        SubtopologyDescription description = topology.Subtopologies[subtopology];
        _context = new TaskContext(topology.ApplicationId, description.Id, partition, collector, stopping);
        _errorHandler = topology.ErrorHandler;

        var builder = new TaskBuilder(_context, engine ?? InMemoryStateStoreEngine.Instance, stateDirectory);
        IReadOnlyList<GraphNode> nodes = topology.NodesBySubtopology[subtopology];

        try
        {
            // Stores first: a join reads the store of a table node that may be built after it.
            foreach (GraphNode node in nodes)
            {
                node.CreateStores(builder);
            }

            foreach (GraphNode node in nodes)
            {
                if (node is ISourceNode source)
                {
                    _sources.Add(source.Topic, source.BuildSource(builder));
                }
            }
        }
        catch (Exception initializationFailure)
        {
            DisposeStores(builder.Disposables, initializationFailure);
            throw;
        }

        _stores = builder.Stores;
        _restoreTargets = builder.RestoreTargets;
        _disposables = builder.Disposables;
    }

    public long DroppedRecords => _context.DroppedRecords;

    /// <summary>
    /// Whether the application stopped while a record waited for a serde. The record is partly processed, so
    /// nothing since the last commit may be committed.
    /// </summary>
    public bool IsInterrupted => _context.Preparation.IsInterrupted;

    /// <summary>The topics this task consumes: source topics and internal repartition topics.</summary>
    public IReadOnlyCollection<string> SourceTopics => _sources.Keys;

    /// <summary>The topics this task's stores are rebuilt from.</summary>
    public IReadOnlyCollection<string> RestoreTopics => _restoreTargets.Keys;

    /// <exception cref="OperationCanceledException">The application stopped, see <see cref="IsInterrupted"/>.</exception>
    public void Process(string topic, in RawRecord record)
    {
        if (!_sources.TryGetValue(topic, out ISourceProcessor? source))
        {
            throw new StreamsException($"Subtopology {_context.SubtopologyId} does not read topic '{topic}'.");
        }

        _context.Timestamp = record.Timestamp;
        try
        {
            source.Process(in record);
        }
        catch (Exception exception)
        {
            // Not a failed record when interrupted: the handler could skip it, and it would be lost.
            _context.Preparation.ThrowIfInterrupted();
            HandleError(exception, topic, in record);
        }

        // Reached while interrupted when a processor caught the exception.
        _context.Preparation.ThrowIfInterrupted();
    }

    /// <summary>
    /// Applies one changelog record to the store it belongs to, without logging it again. Returns false when
    /// the record of a table's source topic cannot be converted and the error handler skips it.
    /// </summary>
    /// <exception cref="OperationCanceledException">The application stopped, see <see cref="IsInterrupted"/>.</exception>
    public bool Restore(string changelogTopic, in RawRecord record)
    {
        if (!_restoreTargets.TryGetValue(changelogTopic, out IRestorableStore? store))
        {
            throw new StreamsException($"No state store of subtopology {_context.SubtopologyId} restores from '{changelogTopic}'.");
        }

        RawRecord stored;
        try
        {
            stored = store.ToStoreFormat(in record);
        }
        catch (Exception exception)
        {
            _context.Preparation.ThrowIfInterrupted();

            // The record was dead-lettered when it was processed, so it is only left out here.
            ResolveError(exception, changelogTopic, in record);
            return false;
        }

        store.Restore(stored.Key.Span, stored.Value.Span, stored.ValueIsNull);
        return true;
    }

    public object? GetStore(string name)
    {
        return _stores.GetValueOrDefault(name);
    }

    public void Dispose()
    {
        DisposeStores(_disposables);
    }

    private static void DisposeStores(List<IDisposable> stores, Exception? initializationFailure = null)
    {
        List<Exception>? failures = null;

        foreach (IDisposable store in stores)
        {
            try
            {
                store.Dispose();
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        stores.Clear();

        CleanupFailures.ThrowIfAny(failures, initializationFailure);
    }

    /// <summary>Asks the error handler about a failed record, and throws unless the record is to be skipped.</summary>
    private ErrorResponse ResolveError(Exception exception, string topic, in RawRecord record)
    {
        ErrorResponse response = _errorHandler is null
            ? ErrorResponse.Fail
            : _errorHandler(new ProcessingError(exception, topic, _context.Partition, record.Offset));

        if (!response.IsSkip)
        {
            throw new StreamsException(
                $"Processing failed for {topic}[{_context.Partition}]@{record.Offset} in subtopology {_context.SubtopologyId}.",
                exception);
        }

        return response;
    }

    private void HandleError(Exception exception, string topic, in RawRecord record)
    {
        ErrorResponse response = ResolveError(exception, topic, in record);
        if (response.DeadLetterTopic is { } deadLetterTopic)
        {
            _context.Collector.Send(
                deadLetterTopic,
                partition: -1,
                record.Key.Span,
                record.KeyIsNull,
                record.Value.Span,
                record.ValueIsNull,
                record.Timestamp,
                RawRecord.CopyHeaders(record.ConsumedHeaders));
        }
    }
}
