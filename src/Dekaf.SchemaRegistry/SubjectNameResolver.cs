using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Dekaf.SchemaRegistry;

internal static class SubjectNameResolver
{
    private const int MaxCachedTopicCount = 1024;
    private static readonly ConditionalWeakTable<string, TopicSubjects> s_topicSubjectsByIdentity = new();
    private static readonly ConcurrentDictionary<string, TopicSubjects> s_topicSubjectNames =
        new(StringComparer.Ordinal);
    private static readonly Queue<string> s_topicSubjectOrder = new(MaxCachedTopicCount);
    private static readonly object s_topicSubjectNamesLock = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string GetTopicSubjectName(string topic, bool isKey)
    {
        if (s_topicSubjectsByIdentity.TryGetValue(topic, out TopicSubjects? subjects))
        {
            return isKey ? subjects.Key : subjects.Value;
        }

        return GetTopicSubjectNameSlow(topic, isKey);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string GetTopicSubjectNameSlow(string topic, bool isKey)
    {
        if (!s_topicSubjectNames.TryGetValue(topic, out TopicSubjects? subjects) || subjects.ShouldPromoteIdentity(topic))
        {
            subjects = s_topicSubjectsByIdentity.GetValue(
                topic,
                static value => GetOrAddTopicSubjects(value));
        }

        return isKey ? subjects.Key : subjects.Value;
    }

    private static TopicSubjects GetOrAddTopicSubjects(string topic)
    {
        if (s_topicSubjectNames.TryGetValue(topic, out TopicSubjects? subjects))
        {
            return subjects;
        }

        lock (s_topicSubjectNamesLock)
        {
            if (s_topicSubjectNames.TryGetValue(topic, out subjects))
            {
                return subjects;
            }

            if (s_topicSubjectOrder.Count >= MaxCachedTopicCount)
            {
                string evictedTopic = s_topicSubjectOrder.Dequeue();
                s_topicSubjectNames.TryRemove(evictedTopic, out _);
            }

            subjects = new TopicSubjects(topic);
            s_topicSubjectNames[topic] = subjects;
            s_topicSubjectOrder.Enqueue(topic);
            return subjects;
        }
    }

    internal static string GetSubjectName(
        SubjectNameStrategy strategy,
        string topic,
        string? recordName,
        bool isKey,
        bool useLegacySubjectNames)
    {
        string suffix = isKey ? "-key" : "-value";
        return strategy switch
        {
            SubjectNameStrategy.TopicName => topic + suffix,
            SubjectNameStrategy.RecordName => useLegacySubjectNames
                ? recordName + suffix
                : RequireRecordName(recordName, strategy),
            SubjectNameStrategy.TopicRecordName => useLegacySubjectNames
                ? $"{topic}-{recordName}{suffix}"
                : $"{topic}-{RequireRecordName(recordName, strategy)}",
            SubjectNameStrategy.AssociatedName => throw new InvalidOperationException(
                "AssociatedName requires asynchronous subject resolution during preparation."),
            _ => topic + suffix
        };
    }

    internal static string GetRecordName(
        Schema schema,
        string fallback,
        int maxSchemaDepth = SchemaDocumentDepth.DefaultMax)
    {
        if (schema.SchemaType is not (SchemaType.Avro or SchemaType.Json))
        {
            return fallback;
        }

        try
        {
            using var document = JsonDocument.Parse(schema.SchemaString, new JsonDocumentOptions { MaxDepth = maxSchemaDepth });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return fallback;
            }

            if (schema.SchemaType == SchemaType.Json &&
                root.TryGetProperty("title", out JsonElement title) &&
                title.ValueKind == JsonValueKind.String &&
                !string.IsNullOrEmpty(title.GetString()))
            {
                return title.GetString()!;
            }

            if (schema.SchemaType == SchemaType.Avro &&
                root.TryGetProperty("name", out JsonElement name) &&
                name.ValueKind == JsonValueKind.String &&
                !string.IsNullOrEmpty(name.GetString()))
            {
                string recordName = name.GetString()!;
                if (recordName.Contains('.'))
                {
                    return recordName;
                }

                if (root.TryGetProperty("namespace", out JsonElement @namespace) &&
                    @namespace.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrEmpty(@namespace.GetString()))
                {
                    return $"{@namespace.GetString()}.{recordName}";
                }

                return recordName;
            }
        }
        catch (JsonException)
        {
            // Schema Registry will report malformed schemas during lookup or registration.
        }

        return fallback;
    }

    private static string RequireRecordName(string? recordName, SubjectNameStrategy strategy)
    {
        if (!string.IsNullOrEmpty(recordName))
        {
            return recordName;
        }

        throw new InvalidOperationException($"{strategy} requires a fully-qualified record name.");
    }

    private sealed class TopicSubjects(string topic)
    {
        private string? _candidateIdentity;

        public string Key
        {
            get;
        } = topic + "-key";
        public string Value
        {
            get;
        } = topic + "-value";

        internal bool ShouldPromoteIdentity(string topic)
        {
            string? candidate = Volatile.Read(ref _candidateIdentity);
            if (ReferenceEquals(candidate, topic))
            {
                return true;
            }

            // One-shot equal strings stay in the bounded value cache. Repeated identities
            // earn the faster weak identity entry on their second observation.
            Volatile.Write(ref _candidateIdentity, topic);
            return false;
        }
    }
}
