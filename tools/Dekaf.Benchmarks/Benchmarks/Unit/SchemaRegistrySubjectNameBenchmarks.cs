using BenchmarkDotNet.Attributes;
using Dekaf.SchemaRegistry;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Guards topic-subject resolution used by rule-executor deserialization.
/// </summary>
[MemoryDiagnoser]
public class SchemaRegistrySubjectNameBenchmarks
{
    private const int HighCardinalityTopicCount = 2048;
    private const string RotatingSchemaTopic = "rotating-schema-topic";
    private readonly string[] _equalTopics =
    [
        new string("benchmark-topic".AsSpan()),
        new string("benchmark-topic".AsSpan())
    ];
    private readonly DeserializerSubjectNameCache _recordSubjectNames =
        DeserializerSubjectNameCache.Create(
            new SchemaRegistryDeserializerConfig
            {
                SubjectNameStrategy = SubjectNameStrategy.RecordName
            })!;
    private readonly Schema _schema = new()
    {
        SchemaType = SchemaType.Json,
        SchemaString = """{ "type": "string", "title": "BenchmarkRecord" }"""
    };
    private readonly string[] _highCardinalityTopics = CreateTopics();
    private int _topicIndex;

    [GlobalSetup]
    public void WarmCache()
    {
        SubjectNameResolver.GetTopicSubjectName(_equalTopics[0], isKey: true);
        SubjectNameResolver.GetTopicSubjectName(_equalTopics[0], isKey: false);
        _recordSubjectNames.GetSubjectName(
            schemaId: 1,
            _schema,
            _equalTopics[0],
            isKey: false,
            fallbackRecordName: "FallbackRecord");

        for (int i = 0; i < _highCardinalityTopics.Length; i++)
        {
            string topic = _highCardinalityTopics[i];
            SubjectNameResolver.GetTopicSubjectName(topic, isKey: false);
            _recordSubjectNames.GetSubjectName(
                schemaId: 1,
                _schema,
                topic,
                isKey: false,
                fallbackRecordName: "FallbackRecord");
        }

        for (int schemaId = 0; schemaId < 65; schemaId++)
        {
            _recordSubjectNames.GetSubjectName(
                schemaId,
                _schema,
                RotatingSchemaTopic,
                isKey: false,
                fallbackRecordName: "FallbackRecord");
        }
    }

    [Benchmark]
    public string ResolveFromDistinctEqualTopicInstance()
    {
        string topic = _equalTopics[_topicIndex++ & 1];
        return SubjectNameResolver.GetTopicSubjectName(topic, isKey: false);
    }

    [Benchmark]
    public string ResolveConfiguredSubjectFromDistinctEqualTopicInstance()
    {
        string topic = _equalTopics[_topicIndex++ & 1];
        return _recordSubjectNames.GetSubjectName(
            schemaId: 1,
            _schema,
            topic,
            isKey: false,
            fallbackRecordName: "FallbackRecord");
    }

    [Benchmark]
    public string CreateDistinctEqualTopicInstance()
    {
        return new("benchmark-topic".AsSpan());
    }

    [Benchmark]
    public string ResolveTopicSubjectFromNewEqualTopicInstance()
    {
        string topic = new string("benchmark-topic".AsSpan());
        return SubjectNameResolver.GetTopicSubjectName(topic, isKey: false);
    }

    [Benchmark]
    public string ResolveConfiguredSubjectFromNewEqualTopicInstance()
    {
        string topic = new string("benchmark-topic".AsSpan());
        return _recordSubjectNames.GetSubjectName(
            schemaId: 1,
            _schema,
            topic,
            isKey: false,
            fallbackRecordName: "FallbackRecord");
    }

    [Benchmark]
    public string ResolveTopicSubjectAcrossMoreThanCacheCapacity()
    {
        string topic = _highCardinalityTopics[_topicIndex++ & (HighCardinalityTopicCount - 1)];
        return SubjectNameResolver.GetTopicSubjectName(topic, isKey: false);
    }

    [Benchmark]
    public string ResolveConfiguredSubjectAcrossMoreThanCacheCapacity()
    {
        string topic = _highCardinalityTopics[_topicIndex++ & (HighCardinalityTopicCount - 1)];
        return _recordSubjectNames.GetSubjectName(
            schemaId: 1,
            _schema,
            topic,
            isKey: false,
            fallbackRecordName: "FallbackRecord");
    }

    [Benchmark(OperationsPerInvoke = 65)]
    public string ResolveConfiguredSubjectAcross65SchemaIds()
    {
        string subject = string.Empty;
        for (int schemaId = 0; schemaId < 65; schemaId++)
        {
            subject = _recordSubjectNames.GetSubjectName(
                schemaId,
                _schema,
                RotatingSchemaTopic,
                isKey: false,
                fallbackRecordName: "FallbackRecord");
        }

        return subject;
    }

    private static string[] CreateTopics()
    {
        string[] topics = new string[HighCardinalityTopicCount];
        for (int i = 0; i < topics.Length; i++)
        {
            topics[i] = $"benchmark-topic-{i}";
        }

        return topics;
    }
}
