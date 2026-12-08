using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryDeleteRecordsTests
{
    private static readonly TopicPartition s_first = new("orders", 0);
    private static readonly TopicPartition s_second = new("orders", 1);

    [Test]
    public async Task MinusOne_DeletesToHighWatermark()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using var admin = new InMemoryAdminClient(cluster);

        IReadOnlyDictionary<TopicPartition, long> result = await admin.DeleteRecordsAsync(
            new Dictionary<TopicPartition, long> { [s_first] = -1 });

        await Assert.That(result[s_first]).IsEqualTo(5L);
        await AssertLogStartsAsync(cluster, first: 5, second: 0);
        await Assert.That(cluster.ReadRecords("orders", 0)).IsEmpty();
        await Assert.That(cluster.ReadRecords("orders", 1)).Count().IsEqualTo(5);
    }

    [Test]
    public async Task OffsetBelowLogStart_ReturnsCurrentLogStart()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long> { [s_first] = 3 });

        IReadOnlyDictionary<TopicPartition, long> result = await admin.DeleteRecordsAsync(
            new Dictionary<TopicPartition, long> { [s_first] = 1 });

        await Assert.That(result[s_first]).IsEqualTo(3L);
        await AssertLogStartsAsync(cluster, first: 3, second: 0);
    }

    [Test]
    [Arguments(-2L)]
    [Arguments(6L)]
    [Arguments(100L)]
    public async Task OffsetOutOfRange_DeletesOnlyFromValidPartitions(long offset)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.DeleteRecordsAsync(
            new Dictionary<TopicPartition, long> { [s_first] = offset, [s_second] = 3 }).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.OffsetOutOfRange);
        await AssertLogStartsAsync(cluster, first: 0, second: 3);
        await Assert.That(cluster.ReadRecords("orders", 0)).Count().IsEqualTo(5);
        await Assert.That(cluster.ReadRecords("orders", 1)).Count().IsEqualTo(2);
    }

    [Test]
    [Arguments("missing", 0)]
    [Arguments("orders", 2)]
    public async Task MissingPartition_DeletesNothing(string topic, int partition)
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.DeleteRecordsAsync(
            new Dictionary<TopicPartition, long> { [s_first] = 3, [new TopicPartition(topic, partition)] = -1 }).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await AssertLogStartsAsync(cluster, first: 0, second: 0);
        await Assert.That(await admin.ListTopicsAsync()).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ScriptedFaultOnLaterPartition_DeletesNothing()
    {
        InMemoryKafkaCluster cluster = await CreateClusterAsync();
        await using var admin = new InMemoryAdminClient(cluster);
        var failure = new InvalidOperationException("scripted");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.Admin, s_second.Topic, s_second.Partition),
            failure);

        InvalidOperationException? error = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DeleteRecordsAsync(
            new Dictionary<TopicPartition, long> { [s_first] = 3, [s_second] = 3 }).AsTask());

        await Assert.That(error).IsSameReferenceAs(failure);
        await AssertLogStartsAsync(cluster, first: 0, second: 0);
        await Assert.That(cluster.ReadRecords("orders", 0)).Count().IsEqualTo(5);
        await Assert.That(cluster.ReadRecords("orders", 1)).Count().IsEqualTo(5);
    }

    private static async Task<InMemoryKafkaCluster> CreateClusterAsync()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "orders",
                Partition = i % 2,
                Key = "key",
                Value = "value"
            });
        }

        return cluster;
    }

    private static async Task AssertLogStartsAsync(InMemoryKafkaCluster cluster, long first, long second)
    {
        await Assert.That(cluster.GetWatermarks(s_first).Low).IsEqualTo(first);
        await Assert.That(cluster.GetWatermarks(s_second).Low).IsEqualTo(second);
    }
}
