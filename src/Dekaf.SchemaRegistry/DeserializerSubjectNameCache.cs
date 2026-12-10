using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Dekaf.SchemaRegistry;

internal sealed class DeserializerSubjectNameCache : IAssociatedNameCacheInvalidationTarget
{
    private const int MaxCachedSubjectCount = 1024;
    private const int MaxAssociatedNameInvalidationRetries = 4;

    private readonly SubjectNameStrategy _strategy;
    private readonly ISubjectNameStrategy? _customStrategy;
    private readonly IAsyncSubjectNameStrategy? _asyncStrategy;
    private readonly bool _useLegacySubjectNames;
    private readonly int _maxSchemaDocumentDepth;
    private readonly ConditionalWeakTable<string, PerTopicSubjectNames> _subjectsByTopicIdentity = new();
    private CacheState _state = new(generation: 0);
    private Queue<CacheKey> _subjectOrder = new(MaxCachedSubjectCount);
    private readonly object _subjectsLock = new();

    private DeserializerSubjectNameCache(
        SubjectNameStrategy strategy,
        ISubjectNameStrategy? customStrategy,
        IAsyncSubjectNameStrategy? asyncStrategy,
        bool useLegacySubjectNames,
        int maxSchemaDocumentDepth)
    {
        _strategy = strategy;
        _customStrategy = customStrategy;
        _asyncStrategy = asyncStrategy;
        _useLegacySubjectNames = useLegacySubjectNames;
        _maxSchemaDocumentDepth = maxSchemaDocumentDepth;
        if (asyncStrategy is AssociatedNameStrategy associatedNameStrategy)
        {
            associatedNameStrategy.RegisterCacheInvalidationTarget(this);
        }
    }

    internal static DeserializerSubjectNameCache? Create(
        ISchemaRegistryClient schemaRegistry,
        SchemaRegistryDeserializerConfig? config)
    {
        return config is null
            ? null
            : Create(
                schemaRegistry,
                config.SubjectNameStrategy,
                config.CustomSubjectNameStrategy,
                config.AsyncSubjectNameStrategy,
                config.UseLegacySubjectNames);
    }

    internal static DeserializerSubjectNameCache? Create(SchemaRegistryDeserializerConfig? config)
    {
        if (config is null)
        {
            return null;
        }

        if (config.AsyncSubjectNameStrategy is not null
            || config is
            {
                CustomSubjectNameStrategy: null,
                SubjectNameStrategy: SubjectNameStrategy.AssociatedName
            })
        {
            throw new InvalidOperationException(
                "An asynchronous subject-name strategy requires a Schema Registry client.");
        }

        if (config.CustomSubjectNameStrategy is null
            && config.SubjectNameStrategy == SubjectNameStrategy.TopicName)
        {
            return null;
        }

        return new DeserializerSubjectNameCache(
            config.SubjectNameStrategy,
            config.CustomSubjectNameStrategy,
            asyncStrategy: null,
            config.UseLegacySubjectNames,
            SchemaDocumentDepth.DefaultMax);
    }

    internal static DeserializerSubjectNameCache? Create(
        ISchemaRegistryClient schemaRegistry,
        SubjectNameStrategy strategy,
        ISubjectNameStrategy? customStrategy,
        IAsyncSubjectNameStrategy? asyncStrategy,
        bool useLegacySubjectNames,
        int maxSchemaDocumentDepth = SchemaDocumentDepth.DefaultMax)
    {
        ArgumentNullException.ThrowIfNull(schemaRegistry);
        if (customStrategy is not null)
        {
            asyncStrategy = null;
        }
        else if (asyncStrategy is null && strategy == SubjectNameStrategy.AssociatedName)
        {
            asyncStrategy = new AssociatedNameStrategy(schemaRegistry);
        }

        if (customStrategy is null
            && asyncStrategy is null
            && strategy == SubjectNameStrategy.TopicName)
        {
            return null;
        }

        return new DeserializerSubjectNameCache(
            strategy,
            customStrategy,
            asyncStrategy,
            useLegacySubjectNames,
            maxSchemaDocumentDepth);
    }

    internal bool RequiresPreparation => _asyncStrategy is not null;
    internal int Generation => Volatile.Read(ref _state).Generation;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadSchemaId(ReadOnlyMemory<byte> data, out int schemaId)
    {
        ReadOnlySpan<byte> span = data.Span;
        if (span.Length >= 5 && span[0] == 0)
        {
            schemaId = BinaryPrimitives.ReadInt32BigEndian(span.Slice(1, 4));
            return true;
        }

        schemaId = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsPrepared(int schemaId, string topic, bool isKey)
    {
        return _asyncStrategy is null
        || Volatile.Read(ref _state).Subjects.TryGetValue(new CacheKey(schemaId, topic, isKey), out _);
    }

    internal bool TryGetPreparedSubject(
        int schemaId,
        string topic,
        bool isKey,
        out PreparedSubject prepared)
    {
        CacheState state = Volatile.Read(ref _state);
        if (state.Subjects.TryGetValue(new CacheKey(schemaId, topic, isKey), out string? subject))
        {
            prepared = new PreparedSubject(subject, state.Generation, state);
            return true;
        }

        prepared = default;
        return false;
    }

    internal bool IsCurrent(in PreparedSubject prepared)
    {
        return prepared.State is null || ReferenceEquals(prepared.State, Volatile.Read(ref _state));
    }

    internal ValueTask PrepareAsync(
        ISchemaRegistryClient schemaRegistry,
        int schemaId,
        string topic,
        bool isKey,
        string fallbackRecordName,
        CancellationToken cancellationToken,
        int? cacheSchemaId = null)
    {
        var key = new CacheKey(cacheSchemaId ?? schemaId, topic, isKey);
        CacheState state = Volatile.Read(ref _state);
        if (_asyncStrategy is null
            || state.Subjects.TryGetValue(key, out _))
        {
            return default;
        }

        return PrepareSlowAsync(
            schemaRegistry,
            schemaId,
            state,
            key,
            topic,
            isKey,
            fallbackRecordName,
            cancellationToken);
    }

    internal string GetSubjectName(
        int schemaId,
        Schema? schema,
        string topic,
        bool isKey,
        string fallbackRecordName)
    {
        if (_asyncStrategy is not null)
        {
            if (TryGetPreparedSubject(schemaId, topic, isKey, out PreparedSubject prepared))
            {
                return prepared.Subject;
            }

            throw new InvalidOperationException(
                "The asynchronous subject-name strategy must be prepared before deserialization.");
        }

        if (_subjectsByTopicIdentity.TryGetValue(topic, out PerTopicSubjectNames? topicSubjects))
        {
            return topicSubjects.GetSubjectName(this, schemaId, schema, topic, isKey, fallbackRecordName);
        }

        var key = new CacheKey(schemaId, topic, isKey);
        if (Volatile.Read(ref _state).Subjects.TryGetValue(key, out string? subject))
        {
            return subject;
        }

        topicSubjects = _subjectsByTopicIdentity.GetValue(topic, static _ => new PerTopicSubjectNames());
        return topicSubjects.GetSubjectName(this, schemaId, schema, topic, isKey, fallbackRecordName);
    }

    internal string ResolveSubjectName(
        Schema? schema,
        string topic,
        bool isKey,
        string fallbackRecordName)
    {
        string recordName = schema is null
            ? fallbackRecordName
            : SubjectNameResolver.GetRecordName(schema, fallbackRecordName, _maxSchemaDocumentDepth);
        return _customStrategy is not null
            ? _customStrategy.GetSubjectName(topic, recordName, isKey)
            : SubjectNameResolver.GetSubjectName(
                _strategy,
                topic,
                recordName,
                isKey,
                _useLegacySubjectNames);
    }

    internal ValueTask<string> ResolveSubjectNameAsync(
        Schema schema,
        string topic,
        bool isKey,
        string fallbackRecordName,
        CancellationToken cancellationToken)
    {
        if (_asyncStrategy is null)
        {
            return new ValueTask<string>(ResolveSubjectName(schema, topic, isKey, fallbackRecordName));
        }

        string recordName = SubjectNameResolver.GetRecordName(schema, fallbackRecordName, _maxSchemaDocumentDepth);
        return _asyncStrategy.GetSubjectNameAsync(topic, recordName, isKey, cancellationToken);
    }

    private async ValueTask PrepareSlowAsync(
        ISchemaRegistryClient schemaRegistry,
        int schemaId,
        CacheState state,
        CacheKey key,
        string topic,
        bool isKey,
        string fallbackRecordName,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < MaxAssociatedNameInvalidationRetries; attempt++)
        {
            if (!ReferenceEquals(state, Volatile.Read(ref _state)))
            {
                state = Volatile.Read(ref _state);
            }

            if (state.Subjects.TryGetValue(key, out _))
            {
                return;
            }

            Schema schema = await schemaRegistry.GetSchemaAsync(schemaId, cancellationToken).ConfigureAwait(false);
            string recordName = SubjectNameResolver.GetRecordName(schema, fallbackRecordName, _maxSchemaDocumentDepth);
            string subject = await _asyncStrategy!.GetSubjectNameAsync(
                    topic,
                    recordName,
                    isKey,
                    cancellationToken)
                .ConfigureAwait(false);
            _ = await schemaRegistry.GetSchemaAsync(schemaId, subject, cancellationToken)
                .ConfigureAwait(false);
            if (AddPreparedSubject(state, key, subject))
            {
                return;
            }
        }

        throw new InvalidOperationException(
            "Associated-name cache changed repeatedly while preparing the deserializer.");
    }

    private bool AddPreparedSubject(
        CacheState state,
        CacheKey key,
        string subject)
    {
        lock (_subjectsLock)
        {
            if (!ReferenceEquals(state, Volatile.Read(ref _state)))
            {
                return false;
            }

            ConcurrentDictionary<CacheKey, string> subjects = state.Subjects;

            if (subjects.TryGetValue(key, out _))
            {
                return true;
            }

            if (_subjectOrder.Count >= MaxCachedSubjectCount)
            {
                CacheKey evictedKey = _subjectOrder.Dequeue();
                subjects.TryRemove(evictedKey, out _);
            }

            subjects[key] = subject;
            _subjectOrder.Enqueue(key);
            return true;
        }
    }

    private string GetSubjectNameByValue(
        int schemaId,
        Schema? schema,
        string topic,
        bool isKey,
        string fallbackRecordName,
        out bool added)
    {
        var key = new CacheKey(schemaId, topic, isKey);
        if (Volatile.Read(ref _state).Subjects.TryGetValue(key, out string? subject))
        {
            added = false;
            return subject;
        }

        return AddSubject(key, schema, fallbackRecordName, out added);
    }

    private string AddSubject(
        CacheKey key,
        Schema? schema,
        string fallbackRecordName,
        out bool added)
    {
        lock (_subjectsLock)
        {
            ConcurrentDictionary<CacheKey, string> subjects = Volatile.Read(ref _state).Subjects;
            if (subjects.TryGetValue(key, out string? subject))
            {
                added = false;
                return subject;
            }

            if (_subjectOrder.Count >= MaxCachedSubjectCount)
            {
                CacheKey evictedKey = _subjectOrder.Dequeue();
                subjects.TryRemove(evictedKey, out _);
            }

            subject = ResolveSubjectName(schema, key.Topic, key.IsKey, fallbackRecordName);

            subjects[key] = subject;
            _subjectOrder.Enqueue(key);
            added = true;
            return subject;
        }
    }

    void IAssociatedNameCacheInvalidationTarget.InvalidateAssociatedNameCache()
    {
        lock (_subjectsLock)
        {
            CacheState current = Volatile.Read(ref _state);
            Volatile.Write(ref _state, new CacheState(current.Generation + 1));
            _subjectOrder = new Queue<CacheKey>(MaxCachedSubjectCount);
        }
    }

    private sealed class PerTopicSubjectNames
    {
        private const int MaxCachedSchemaCount = 64;

        private readonly ConcurrentDictionary<SchemaKey, string> _subjects = new();
        private readonly object _subjectsLock = new();

        internal string GetSubjectName(
            DeserializerSubjectNameCache owner,
            int schemaId,
            Schema? schema,
            string topic,
            bool isKey,
            string fallbackRecordName)
        {
            var key = new SchemaKey(schemaId, isKey);
            if (_subjects.TryGetValue(key, out string? subject))
            {
                return subject;
            }

            subject = owner.GetSubjectNameByValue(
                schemaId,
                schema,
                topic,
                isKey,
                fallbackRecordName,
                out bool added);
            return added ? TryAddSubject(key, subject) : subject;
        }

        private string TryAddSubject(SchemaKey key, string subject)
        {
            lock (_subjectsLock)
            {
                if (_subjects.TryGetValue(key, out string? cachedSubject))
                {
                    return cachedSubject;
                }

                // Overflow remains in the bounded value cache instead of evicting an
                // identity entry and turning rotating schema IDs into lock contention.
                if (_subjects.Count >= MaxCachedSchemaCount)
                {
                    return subject;
                }

                _subjects[key] = subject;
                return subject;
            }
        }
    }

    private readonly record struct CacheKey(int SchemaId, string Topic, bool IsKey);

    private readonly record struct SchemaKey(int SchemaId, bool IsKey);

    internal readonly record struct PreparedSubject(string Subject, int Generation, object? State);

    private sealed class CacheState(int generation)
    {
        internal ConcurrentDictionary<CacheKey, string> Subjects
        {
            get;
        } = new();
        internal int Generation
        {
            get;
        } = generation;
    }
}
