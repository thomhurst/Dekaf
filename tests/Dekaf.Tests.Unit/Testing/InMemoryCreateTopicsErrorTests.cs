using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The real CreateTopicsAsync sends these requests, and Kafka 4.4.0 answers each topic.
/// </summary>
public sealed class InMemoryCreateTopicsErrorTests
{
    public static IEnumerable<(string Case, Func<NewTopic> Topic, ErrorCode Expected)> InvalidTopics()
    {
        yield return ("partitions 0", static () => new NewTopic { Name = "orders", NumPartitions = 0 }, ErrorCode.InvalidPartitions);
        yield return ("partitions -2", static () => new NewTopic { Name = "orders", NumPartitions = -2 }, ErrorCode.InvalidPartitions);
        yield return ("replication 0", static () => new NewTopic { Name = "orders", ReplicationFactor = 0 }, ErrorCode.InvalidReplicationFactor);
        yield return ("replication -2", static () => new NewTopic { Name = "orders", ReplicationFactor = -2 }, ErrorCode.InvalidReplicationFactor);
        yield return ("partitions 0, replication 0", static () => new NewTopic { Name = "orders", NumPartitions = 0, ReplicationFactor = 0 }, ErrorCode.InvalidReplicationFactor);
        yield return ("partitions 0, replication 2", static () => new NewTopic { Name = "orders", NumPartitions = 0, ReplicationFactor = 2 }, ErrorCode.InvalidPartitions);
        yield return ("blank name", static () => new NewTopic { Name = "" }, ErrorCode.InvalidTopicException);
        yield return ("whitespace name", static () => new NewTopic { Name = " " }, ErrorCode.InvalidTopicException);
        yield return ("negative assigned partition", static () => Assigned(-1, [0]), ErrorCode.InvalidReplicaAssignment);
        yield return ("empty assigned replicas", static () => Assigned(0, []), ErrorCode.InvalidReplicaAssignment);
        yield return ("repeated assigned broker", static () => Assigned(0, [0, 0]), ErrorCode.InvalidReplicaAssignment);
        yield return ("negative assigned broker", static () => Assigned(0, [-1]), ErrorCode.InvalidReplicaAssignment);
    }

    [Test]
    [MethodDataSource(nameof(InvalidTopics))]
    public async Task InvalidTopic_FailsWithKafkaErrorAndCreatesTheOthers(string testCase, Func<NewTopic> invalid, ErrorCode expected)
    {
        foreach (bool validateOnly in new[] { false, true })
        {
            var cluster = new InMemoryKafkaCluster();
            await using var admin = new InMemoryAdminClient(cluster);

            KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
                [new NewTopic { Name = "before" }, invalid(), new NewTopic { Name = "after" }],
                new CreateTopicsOptions { ValidateOnly = validateOnly }).AsTask());

            await Assert.That(error!.ErrorCode).IsEqualTo(expected);
            string[] created = validateOnly ? [] : ["before", "after"];
            await Assert.That(cluster.ListTopics()).IsEquivalentTo(created);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedName_IsInvalidRequestAndCreatesTheOthers(bool validateOnly)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "a" }, new NewTopic { Name = "orders" }, new NewTopic { Name = "orders" }, new NewTopic { Name = "b" }],
            new CreateTopicsOptions { ValidateOnly = validateOnly }).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.InvalidRequest);
        string[] created = validateOnly ? [] : ["a", "b"];
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(created);
    }

    [Test]
    public async Task RepeatedName_IsReportedAfterTheOtherTopics()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "orders" }, new NewTopic { Name = "orders" }, new NewTopic { Name = "invalid", NumPartitions = 0 }]).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.InvalidPartitions);
        await Assert.That(cluster.ListTopics()).IsEmpty();
    }

    [Test]
    public async Task RepeatedInvalidOrBlankName_IsInvalidRequest()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? invalid = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "orders", NumPartitions = 0 }, new NewTopic { Name = "orders", NumPartitions = 0 }]).AsTask());
        KafkaException? blank = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "" }, new NewTopic { Name = "" }]).AsTask());

        await Assert.That(invalid!.ErrorCode).IsEqualTo(ErrorCode.InvalidRequest);
        await Assert.That(blank!.ErrorCode).IsEqualTo(ErrorCode.InvalidRequest);
        await Assert.That(cluster.ListTopics()).IsEmpty();
    }

    [Test]
    public async Task RepeatedName_StillAppliesPlannedFaults()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        var unscoped = new InvalidOperationException("unscoped");
        var scoped = new InvalidOperationException("orders");
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.Admin), unscoped);

        InvalidOperationException? first = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "orders" }, new NewTopic { Name = "orders" }]).AsTask());
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.Admin, topic: "orders"), scoped);
        InvalidOperationException? second = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "orders" }, new NewTopic { Name = "orders" }]).AsTask());
        KafkaException? third = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "orders" }, new NewTopic { Name = "orders" }]).AsTask());
        await admin.CreateTopicsAsync([new NewTopic { Name = "orders" }]);

        await Assert.That(first).IsSameReferenceAs(unscoped);
        await Assert.That(second).IsSameReferenceAs(scoped);
        await Assert.That(third!.ErrorCode).IsEqualTo(ErrorCode.InvalidRequest);
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["orders"]);
    }

    [Test]
    public async Task ExistingTopic_IsReportedBeforeOtherErrors()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "orders", NumPartitions = 0 }]).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.TopicAlreadyExists);
    }

    [Test]
    public async Task NullArguments_StillThrowBeforeSending()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        _ = await Assert.ThrowsAsync<ArgumentNullException>(() => admin.CreateTopicsAsync(null!).AsTask());
        _ = await Assert.ThrowsAsync<ArgumentNullException>(() => admin.CreateTopicsAsync([null!]).AsTask());
        _ = await Assert.ThrowsAsync<ArgumentNullException>(() => admin.CreateTopicsAsync([new NewTopic { Name = null! }]).AsTask());
        _ = await Assert.ThrowsAsync<ArgumentNullException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = "orders", ReplicaAssignments = new Dictionary<int, IReadOnlyList<int>> { [0] = null! } }]).AsTask());
    }

    [Test]
    public async Task CreateTopicsDetailedAsync_KeepsItsArgumentChecks()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => admin.CreateTopicsDetailedAsync(
            [new NewTopic { Name = "orders", NumPartitions = 0 }]).AsTask());
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => admin.CreateTopicsDetailedAsync(
            [new NewTopic { Name = "orders", ReplicationFactor = 0 }]).AsTask());
        _ = await Assert.ThrowsAsync<ArgumentException>(() => admin.CreateTopicsDetailedAsync(
            [new NewTopic { Name = "orders" }, new NewTopic { Name = "orders" }]).AsTask());
        _ = await Assert.ThrowsAsync<ArgumentException>(() => admin.CreateTopicsDetailedAsync(
            [new NewTopic { Name = " " }]).AsTask());
    }

    [Test]
    public async Task UnregisterBrokerAsync_UnknownBroker_IsBrokerIdNotRegistered()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.UnregisterBrokerAsync(99).AsTask());
        await admin.UnregisterBrokerAsync(0);

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.BrokerIdNotRegistered);
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => admin.UnregisterBrokerAsync(-1).AsTask());
    }

    private static NewTopic Assigned(int partition, int[] replicas)
    {
        return new NewTopic { Name = "orders", ReplicaAssignments = new Dictionary<int, IReadOnlyList<int>> { [partition] = replicas } };
    }
}
