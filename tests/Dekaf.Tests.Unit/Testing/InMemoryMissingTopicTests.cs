using System.Buffers;
using System.Text;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Serialization;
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
        WithLatency
    }

    public enum FirePath
    {
        Message,
        TopicKeyValue,
        ForTopic,
        AsyncSerializer,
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
    [MatrixDataSource]
    public async Task FireAsync_ThrowsTimeoutOnlyForMissingTopic(
        [MatrixMethod<InMemoryMissingTopicTests>(nameof(MissingTopics))] Case missing,
        [Matrix] FirePath path)
    {
        InMemoryKafkaCluster cluster = CreateCluster(missing.AutoCreate);
        await using InMemoryProducer<string, string> producer = CreateFireProducer(cluster, path);

        if (missing.Expected == ErrorCode.UnknownTopicOrPartition)
        {
            KafkaTimeoutException? exception = await Assert.That(async () => await FireAsync(producer, missing.Name, path))
                .Throws<KafkaTimeoutException>();
            await AssertMissingTopicTimeoutAsync(exception);
        }
        else
        {
            await FireAsync(producer, missing.Name, path);
        }

        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["existing.topic"]);
    }

    [Test]
    [MatrixDataSource]
    public async Task FireAsync_DeliveryHandlerReceivesSameErrorAsRealProducer(
        [MatrixMethod<InMemoryMissingTopicTests>(nameof(MissingTopics))] Case missing,
        [Matrix] bool forTopic)
    {
        InMemoryKafkaCluster cluster = CreateCluster(missing.AutoCreate);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        var errors = new List<Exception?>();

        if (forTopic)
        {
            await producer.ForTopic(missing.Name).FireAsync("key", "value", (_, error) => errors.Add(error));
        }
        else
        {
            await producer.FireAsync(CreateMessage(missing.Name), (_, error) => errors.Add(error));
        }

        await Assert.That(errors.Count).IsEqualTo(1);
        if (missing.Expected == ErrorCode.UnknownTopicOrPartition)
        {
            await AssertMissingTopicTimeoutAsync(errors[0] as KafkaTimeoutException);
        }
        else
        {
            var exception = errors[0] as ProduceException;
            await Assert.That(exception).IsNotNull();
            await Assert.That(exception!.ErrorCode).IsEqualTo(missing.Expected);
        }

        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["existing.topic"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NegativePartition_IsRejectedBeforeTopicLookup(bool autoCreate)
    {
        // ProducerUnknownPartitionTests pins the same results for the real producer.
        InMemoryKafkaCluster cluster = CreateCluster(autoCreate);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        var message = new ProducerMessage<string, string> { Topic = "missing", Key = "key", Value = "value", Partition = -1 };
        Exception? delivered = null;

        await producer.FireAsync(message);
        await producer.FireAsync(message, (_, error) => delivered = error);
        ArgumentOutOfRangeException? produced = await Assert.That(async () => await producer.ProduceAsync(message))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(delivered).IsTypeOf<ArgumentOutOfRangeException>();
        await Assert.That(((ArgumentOutOfRangeException)delivered!).ParamName).IsEqualTo("partition");
        await Assert.That(produced!.ParamName).IsEqualTo("partition");
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["existing.topic"]);
    }

    [Test]
    public async Task FireAsync_InjectedTimeoutOnExistingTopic_IsADeliveryFailure()
    {
        InMemoryKafkaCluster cluster = CreateCluster(autoCreate: false);
        cluster.FailProduces("existing.topic", new KafkaTimeoutException("delivery timeout"));
        await using var producer = new InMemoryProducer<string, string>(cluster);

        await producer.FireAsync("existing.topic", "key", "value");

        await Assert.That(cluster.ReadRecords("existing.topic").Count).IsEqualTo(0);
    }

    [Test]
    public async Task FireAsync_InjectedFailureOnMissingTopic_TakesPrecedence()
    {
        InMemoryKafkaCluster cluster = CreateCluster(autoCreate: false);
        var failure = new ProduceException("injected");
        cluster.FailProduces("missing", failure);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        Exception? delivered = null;

        await producer.FireAsync("missing", "key", "value");
        await producer.FireAsync(CreateMessage("missing"), (_, error) => delivered = error);

        await Assert.That(delivered).IsSameReferenceAs(failure);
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
        if (missing.Expected == ErrorCode.UnknownTopicOrPartition)
        {
            await AssertMissingTopicTimeoutAsync(partitions as KafkaTimeoutException);
        }
        else
        {
            await Assert.That(partitions).IsNotTypeOf<KafkaTimeoutException>();
        }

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

    private static ProducerMessage<string, string> CreateMessage(string topic)
    {
        return new ProducerMessage<string, string> { Topic = topic, Key = "key", Value = "value" };
    }

    private static async Task AssertMissingTopicTimeoutAsync(KafkaTimeoutException? exception)
    {
        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(exception.TimeoutKind).IsEqualTo(TimeoutKind.Metadata);
        await Assert.That(exception.IsRetriable).IsFalse();
    }

    private static InMemoryProducer<string, string> CreateFireProducer(InMemoryKafkaCluster cluster, FirePath path)
    {
        if (path == FirePath.WithLatency)
        {
            cluster.ProduceLatency = TimeSpan.FromMilliseconds(1);
        }

        return path == FirePath.AsyncSerializer
            ? new InMemoryProducer<string, string>(cluster, Serializers.String, new AsyncStringSerializer())
            : new InMemoryProducer<string, string>(cluster);
    }

    private static ValueTask FireAsync(InMemoryProducer<string, string> producer, string topic, FirePath path)
    {
        return path switch
        {
            FirePath.TopicKeyValue => producer.FireAsync(topic, "key", "value"),
            FirePath.ForTopic => producer.ForTopic(topic).FireAsync("key", "value"),
            _ => producer.FireAsync(CreateMessage(topic))
        };
    }

    private sealed class AsyncStringSerializer : IAsyncSerializer<string>
    {
        public async ValueTask SerializeAsync(
            string value,
            IBufferWriter<byte> destination,
            SerializationContext context,
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            destination.Write(Encoding.UTF8.GetBytes(value));
        }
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
            default:
                await producer.ProduceAsync(message);
                break;
        }
    }
}
