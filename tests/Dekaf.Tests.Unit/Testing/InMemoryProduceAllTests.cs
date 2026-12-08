using System.Buffers;
using System.Text;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Serialization;
using Dekaf.Testing;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryProduceAllTests
{
    private const string Topic = "orders";

    private static readonly KafkaFaultScope s_produceScope = new(KafkaFaultOperation.Produce, Topic);

    public enum Overload
    {
        Messages,
        KeyValues,
        TopicProducerMessages,
        TopicProducerKeyValues
    }

    [Test]
    public async Task FailedTopic_OtherTopicIsStillWritten()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("bad");
        cluster.CreateTopic("good");
        var failure = new ProduceException("rejected");
        cluster.FailProduces("bad", failure);
        await using var producer = new InMemoryProducer<string, string>(cluster);

        ProduceException? actual = await Assert.ThrowsAsync<ProduceException>(() => producer.ProduceAllAsync(
        [
            new ProducerMessage<string, string> { Topic = "bad", Key = "k", Value = "1" },
            new ProducerMessage<string, string> { Topic = "good", Key = "k", Value = "2" }
        ]));

        await Assert.That(actual).IsSameReferenceAs(failure);
        await Assert.That(cluster.ReadRecords("bad").Count).IsEqualTo(0);
        await Assert.That(cluster.ReadRecords("good").Count).IsEqualTo(1);
    }

    [Test]
    [MatrixDataSource]
    public async Task FailedMessages_OthersAreWrittenAndFirstFailureIsThrown([Matrix] Overload overload)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        var first = new ProduceException(ErrorCode.MessageTooLarge, "first");
        cluster.FaultPlan.Fail(s_produceScope, first);
        cluster.FaultPlan.Fail(s_produceScope, new InvalidOperationException("second"));
        await using var producer = new InMemoryProducer<string, string>(cluster);

        ProduceException? actual = await Assert.ThrowsAsync<ProduceException>(
            () => ProduceAllAsync(producer, overload, ["1", "2", "3", "4"]));

        await Assert.That(actual).IsSameReferenceAs(first);
        await Assert.That(ReadValues(cluster)).IsEquivalentTo(["3", "4"], CollectionOrdering.Matching);
    }

    [Test]
    [MatrixDataSource]
    public async Task CancellationThenFault_ThrowsFaultLikeRealProducer([Matrix] Overload overload)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        var fault = new ProduceException("fault");
        cluster.FaultPlan.Fail(s_produceScope, new OperationCanceledException());
        cluster.FaultPlan.Fail(s_produceScope, fault);
        cluster.FaultPlan.Fail(s_produceScope, new OperationCanceledException());
        await using var producer = new InMemoryProducer<string, string>(cluster);

        ProduceException? actual = await Assert.ThrowsAsync<ProduceException>(
            () => ProduceAllAsync(producer, overload, ["1", "2", "3", "4"]));

        await Assert.That(actual).IsSameReferenceAs(fault);
        await Assert.That(ReadValues(cluster)).IsEquivalentTo(["4"]);
    }

    [Test]
    [MatrixDataSource]
    public async Task SerializerFailure_OthersAreWritten([Matrix] Overload overload)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(
            cluster, Serializers.String, new RejectingSerializer("2"));

        _ = await Assert.ThrowsAsync<FormatException>(
            () => ProduceAllAsync(producer, overload, ["1", "2", "3"]));

        await Assert.That(ReadValues(cluster)).IsEquivalentTo(["1", "3"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task InvalidPartition_OthersAreWritten()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);

        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => producer.ProduceAllAsync(
        [
            new ProducerMessage<string, string> { Topic = Topic, Partition = 7, Value = "1" },
            new ProducerMessage<string, string> { Topic = Topic, Partition = 0, Value = "2" }
        ]));

        await Assert.That(ReadValues(cluster)).IsEquivalentTo(["2"]);
    }

    [Test]
    [MatrixDataSource]
    public async Task CancelledToken_WritesNothing([Matrix] Overload overload)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);

        _ = await Assert.That(async () => await ProduceAllAsync(
                producer, overload, ["1", "2"], new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();

        await Assert.That(ReadValues(cluster)).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task CancelledDuringSend_StopsWithoutWritingTheRest([Matrix] Overload overload)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(s_produceScope);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        using var cancellation = new CancellationTokenSource();

        Task<RecordMetadata[]> pending = ProduceAllAsync(producer, overload, ["1", "2"], cancellation.Token);
        await barrier.WaitUntilEnteredAsync();
        await cancellation.CancelAsync();

        _ = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        await Assert.That(ReadValues(cluster)).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task DisposedProducer_WritesNothing([Matrix] Overload overload)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        ITopicProducer<string, string> topicProducer = producer.ForTopic(Topic);
        await producer.DisposeAsync();

        _ = await Assert.ThrowsAsync<ObjectDisposedException>(
            () => ProduceAllAsync(producer, topicProducer, overload, ["1", "2"], CancellationToken.None));

        await Assert.That(ReadValues(cluster)).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task PausedFirstMessage_KeepsPartitionAndMetadataOrder([Matrix] Overload overload)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(s_produceScope);
        await using var producer = new InMemoryProducer<string, string>(cluster);

        Task<RecordMetadata[]> pending = ProduceAllAsync(producer, overload, ["1", "2", "3"]);
        await barrier.WaitUntilEnteredAsync();
        barrier.Release();
        RecordMetadata[] results = await pending;

        await Assert.That(results.Select(result => result.Offset))
            .IsEquivalentTo([0L, 1L, 2L], CollectionOrdering.Matching);
        await Assert.That(ReadValues(cluster))
            .IsEquivalentTo(["1", "2", "3"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task InputThrowsWhileEnumerated_WritesNothing()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var producer = new InMemoryProducer<string, string>(cluster);

        _ = await Assert.ThrowsAsync<FormatException>(() => producer.ProduceAllAsync(Topic, ThrowAfterFirst()));

        await Assert.That(ReadValues(cluster)).IsEmpty();

        static IEnumerable<(string? Key, string Value)> ThrowAfterFirst()
        {
            yield return ("k", "1");
            throw new FormatException("input");
        }
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic);
        return cluster;
    }

    private static string[] ReadValues(InMemoryKafkaCluster cluster)
    {
        return cluster.ReadRecords(Topic)
            .Select(record => Encoding.UTF8.GetString(record.Value.ToArray()))
            .ToArray();
    }

    private static Task<RecordMetadata[]> ProduceAllAsync(
        InMemoryProducer<string, string> producer,
        Overload overload,
        string[] values,
        CancellationToken cancellationToken = default)
    {
        return ProduceAllAsync(producer, producer.ForTopic(Topic), overload, values, cancellationToken);
    }

    private static Task<RecordMetadata[]> ProduceAllAsync(
        InMemoryProducer<string, string> producer,
        ITopicProducer<string, string> topicProducer,
        Overload overload,
        string[] values,
        CancellationToken cancellationToken)
    {
        return overload switch
        {
            Overload.Messages => producer.ProduceAllAsync(
                values.Select(value => new ProducerMessage<string, string> { Topic = Topic, Key = "k", Value = value }),
                cancellationToken),
            Overload.KeyValues => producer.ProduceAllAsync(
                Topic, values.Select(value => ((string?)"k", value)), cancellationToken),
            Overload.TopicProducerMessages => topicProducer.ProduceAllAsync(
                values.Select(value => new TopicProducerMessage<string, string> { Key = "k", Value = value }),
                cancellationToken),
            Overload.TopicProducerKeyValues => topicProducer.ProduceAllAsync(
                values.Select(value => ((string?)"k", value)), cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(overload))
        };
    }

    private sealed class RejectingSerializer(string rejected) : ISerializer<string>
    {
        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            if (value == rejected)
            {
                throw new FormatException("rejected value");
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }
}
