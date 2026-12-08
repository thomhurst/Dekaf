using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// Results for a topic that does not exist and is not created automatically.
/// BrokerErrorCodeTests in the integration suite pins the same results for the real clients.
/// </summary>
public sealed class InMemoryMissingTopicTests
{
    public enum ProducePath
    {
        Message,
        TopicKeyValue,
        ExplicitPartition,
        ForTopic,
        Transaction,
        DeliveryHandler,
        WithLatency
    }

    public sealed record Case(string Name, bool AutoCreate, ErrorCode Expected);

    public static IEnumerable<Case> MissingTopics()
    {
        yield return new Case("missing", false, ErrorCode.UnknownTopicOrPartition);
        // Kafka does not create a name that differs from an existing topic only in '.' and '_'.
        yield return new Case("existing_topic", true, ErrorCode.UnknownTopicOrPartition);
        foreach (string name in InMemoryTopicMutationTests.InvalidTopicNames())
        {
            yield return new Case(name, true, ErrorCode.InvalidTopicException);
            yield return new Case(name, false, ErrorCode.InvalidTopicException);
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task Produce_ThrowsProduceExceptionWithoutCreatingTopic(
        [MatrixMethod<InMemoryMissingTopicTests>(nameof(MissingTopics))] Case missing,
        [Matrix] ProducePath path)
    {
        InMemoryKafkaCluster cluster = CreateCluster(missing.AutoCreate);
        if (path == ProducePath.WithLatency)
        {
            cluster.ProduceLatency = TimeSpan.FromMilliseconds(1);
        }

        await using var producer = new InMemoryProducer<string, string>(cluster);

        ProduceException? exception = await Assert.That(async () => await ProduceAsync(producer, missing.Name, path))
            .Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(missing.Expected);
        await Assert.That(exception.IsRetriable).IsFalse();
        await Assert.That(exception.Topic).IsEqualTo(missing.Name);
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["existing.topic"]);
    }

    [Test]
    public async Task Produce_MissingTopic_ReturnsFaultedTaskInsteadOfThrowingSynchronously()
    {
        await using var producer = new InMemoryProducer<string, string>(CreateCluster(autoCreate: false));

        Task<RecordMetadata> produce = producer.ProduceAsync("missing", "key", "value").AsTask();

        await Assert.That(async () => await produce).Throws<ProduceException>();
    }

    [Test]
    [MethodDataSource(nameof(MissingTopics))]
    public async Task FireAsync_DoesNotThrowOrCreateTopic(Case missing)
    {
        InMemoryKafkaCluster cluster = CreateCluster(missing.AutoCreate);
        await using var producer = new InMemoryProducer<string, string>(cluster);

        await producer.FireAsync(missing.Name, "key", "value");

        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["existing.topic"]);
    }

    [Test]
    [MethodDataSource(nameof(MissingTopics))]
    public async Task Metadata_ReportsSameErrorWithoutCreatingTopic(Case missing)
    {
        InMemoryKafkaCluster cluster = CreateCluster(missing.AutoCreate);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? partitions = await Assert.That(async () => await producer.GetPartitionsForAsync(missing.Name))
            .Throws<KafkaException>();
        IReadOnlyDictionary<string, TopicDescription> described = await admin.DescribeTopicsAsync(
            [missing.Name], new DescribeTopicsOptions { AllowAutoTopicCreation = true });
        IReadOnlyDictionary<string, TopicDescription> describedPartitions =
            await admin.DescribeTopicPartitionsAsync([missing.Name]);

        await Assert.That(partitions!.ErrorCode).IsEqualTo(missing.Expected);
        await Assert.That(described[missing.Name].ErrorCode).IsEqualTo(missing.Expected);
        await Assert.That(describedPartitions[missing.Name].ErrorCode).IsEqualTo(missing.Expected);
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["existing.topic"]);
    }

    [Test]
    [MethodDataSource(nameof(MissingTopics))]
    public async Task ClusterInspection_ThrowsInvalidOperationWithoutCreatingTopic(Case missing)
    {
        InMemoryKafkaCluster cluster = CreateCluster(missing.AutoCreate);

        await Assert.That(() => cluster.ReadRecords(missing.Name)).Throws<InvalidOperationException>();
        await Assert.That(() => cluster.GetTopicPartitions(missing.Name)).Throws<InvalidOperationException>();
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["existing.topic"]);
    }

    [Test]
    public async Task Produce_ValidName_CreatesTopic()
    {
        InMemoryKafkaCluster cluster = CreateCluster(autoCreate: true);
        await using var producer = new InMemoryProducer<string, string>(cluster);

        await producer.ProduceAsync("Valid.name_1-a", "key", "value");

        await Assert.That(cluster.ReadRecords("Valid.name_1-a").Count).IsEqualTo(1);
    }

    private static InMemoryKafkaCluster CreateCluster(bool autoCreate)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = autoCreate });
        cluster.CreateTopic("existing.topic");
        return cluster;
    }

    private static async Task ProduceAsync(InMemoryProducer<string, string> producer, string topic, ProducePath path)
    {
        var message = new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Partition = path == ProducePath.ExplicitPartition ? 0 : null
        };
        switch (path)
        {
            case ProducePath.TopicKeyValue:
                await producer.ProduceAsync(topic, "key", "value");
                break;
            case ProducePath.ForTopic:
                await producer.ForTopic(topic).ProduceAsync("key", "value");
                break;
            case ProducePath.Transaction:
                await producer.InitTransactionsAsync();
                await using (ITransaction<string, string> transaction = producer.BeginTransaction())
                {
                    await transaction.ProduceAsync(message);
                }

                break;
            case ProducePath.DeliveryHandler:
                Exception? error = null;
                await producer.FireAsync(message, (_, deliveryError) => error = deliveryError);
                if (error is not null)
                {
                    throw error;
                }

                break;
            default:
                await producer.ProduceAsync(message);
                break;
        }
    }
}
