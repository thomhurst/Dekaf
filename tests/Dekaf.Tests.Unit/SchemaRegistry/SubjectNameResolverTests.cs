using Dekaf.SchemaRegistry;

namespace Dekaf.Tests.Unit.SchemaRegistry;

[NotInParallel]
public sealed class SubjectNameResolverTests
{
    [Test]
    public async Task GetTopicSubjectName_EqualTopicInstancesReturnEqualSubjects()
    {
        string firstTopic = new string("orders".AsSpan());
        string secondTopic = new string("orders".AsSpan());

        string firstKey = SubjectNameResolver.GetTopicSubjectName(firstTopic, isKey: true);
        string secondKey = SubjectNameResolver.GetTopicSubjectName(secondTopic, isKey: true);
        string firstValue = SubjectNameResolver.GetTopicSubjectName(firstTopic, isKey: false);
        string secondValue = SubjectNameResolver.GetTopicSubjectName(secondTopic, isKey: false);

        await Assert.That(firstTopic).IsNotSameReferenceAs(secondTopic);
        await Assert.That(firstKey).IsEqualTo(secondKey);
        await Assert.That(firstValue).IsEqualTo(secondValue);
        await Assert.That(firstKey).IsEqualTo("orders-key");
        await Assert.That(firstValue).IsEqualTo("orders-value");
    }

    [Test]
    public async Task GetTopicSubjectName_EqualTopicInstancesRemainEqualAfterConcurrentEviction()
    {
        const int churnTopicCount = 2048;
        string topicValue = $"subject-eviction-{Guid.NewGuid():N}";
        string firstTopic = new string(topicValue.AsSpan());
        string secondTopic = new string(topicValue.AsSpan());
        var startEviction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var churnTask = Task.Run(async () =>
        {
            await startEviction.Task;
            for (int index = 0; index < churnTopicCount; index++)
            {
                SubjectNameResolver.GetTopicSubjectName(
                    $"{topicValue}-churn-{index}",
                    isKey: false);
            }
        });

        string first = SubjectNameResolver.GetTopicSubjectName(firstTopic, isKey: false);
        startEviction.SetResult();
        await churnTask;
        string second = SubjectNameResolver.GetTopicSubjectName(secondTopic, isKey: false);

        await Assert.That(firstTopic).IsNotSameReferenceAs(secondTopic);
        await Assert.That(first).IsNotSameReferenceAs(second);
        await Assert.That(second).IsEqualTo(first);
        await Assert.That(second).IsEqualTo($"{topicValue}-value");
    }

    [Test]
    public async Task DeserializerSubjectNameCache_CustomStrategyReusesEqualTopicValues()
    {
        var strategy = new CountingRecordSubjectNameStrategy();
        DeserializerSubjectNameCache cache = DeserializerSubjectNameCache.Create(
            new SchemaRegistryDeserializerConfig
            {
                CustomSubjectNameStrategy = strategy
            })!;
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "object", "title": "Order" }"""
        };
        string firstTopic = new string("orders".AsSpan());
        string secondTopic = new string("orders".AsSpan());

        string first = cache.GetSubjectName(1, schema, firstTopic, isKey: false, "Fallback");
        string second = cache.GetSubjectName(1, schema, secondTopic, isKey: false, "Fallback");

        await Assert.That(first).IsSameReferenceAs(second);
        await Assert.That(first).IsEqualTo("orders-Order");
        await Assert.That(strategy.CallCount).IsEqualTo(1);
    }

    [Test]
    public async Task SubjectCaches_StableTopicInstancesSurviveContentCacheEviction()
    {
        const int topicCount = 2048;
        string[] topics = new string[topicCount];
        var strategy = new CountingRecordSubjectNameStrategy();
        DeserializerSubjectNameCache cache = DeserializerSubjectNameCache.Create(
            new SchemaRegistryDeserializerConfig
            {
                CustomSubjectNameStrategy = strategy
            })!;
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "object", "title": "Order" }"""
        };

        topics[0] = "orders-0";
        string firstTopicSubject = SubjectNameResolver.GetTopicSubjectName(topics[0], isKey: false);
        string firstConfiguredSubject = cache.GetSubjectName(1, schema, topics[0], isKey: false, "Fallback");

        for (int i = 1; i < topics.Length; i++)
        {
            string topic = $"orders-{i}";
            topics[i] = topic;
            SubjectNameResolver.GetTopicSubjectName(topic, isKey: false);
            cache.GetSubjectName(1, schema, topic, isKey: false, "Fallback");
        }

        string topicSubject = SubjectNameResolver.GetTopicSubjectName(topics[0], isKey: false);
        string configuredSubject = cache.GetSubjectName(1, schema, topics[0], isKey: false, "Fallback");

        await Assert.That(topicSubject).IsSameReferenceAs(firstTopicSubject);
        await Assert.That(configuredSubject).IsSameReferenceAs(firstConfiguredSubject);
        await Assert.That(topicSubject).IsEqualTo("orders-0-value");
        await Assert.That(configuredSubject).IsEqualTo("orders-0-Order");
        await Assert.That(strategy.CallCount).IsEqualTo(topicCount);
    }

    [Test]
    public async Task DeserializerSubjectNameCache_OverflowRetainsIdentityEntries()
    {
        const int schemaCount = 1025;
        var strategy = new CountingRecordSubjectNameStrategy();
        DeserializerSubjectNameCache cache = DeserializerSubjectNameCache.Create(
            new SchemaRegistryDeserializerConfig
            {
                CustomSubjectNameStrategy = strategy
            })!;
        var schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = """{ "type": "object", "title": "Order" }"""
        };
        const string topic = "orders";

        for (int schemaId = 0; schemaId < schemaCount; schemaId++)
        {
            cache.GetSubjectName(schemaId, schema, topic, isKey: false, "Fallback");
        }

        cache.GetSubjectName(0, schema, topic, isKey: false, "Fallback");

        await Assert.That(strategy.CallCount).IsEqualTo(schemaCount);
    }

    private sealed class CountingRecordSubjectNameStrategy : ISubjectNameStrategy
    {
        public int CallCount
        {
            get; private set;
        }

        public string GetSubjectName(string topic, string? recordType, bool isKey)
        {
            CallCount++;
            return $"{topic}-{recordType}";
        }
    }
}
