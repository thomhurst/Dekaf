using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The expected results were recorded with the real admin client against Kafka 4.4.0.
/// </summary>
public sealed class InMemoryPartitionAdminTests
{
    private static readonly TopicPartition s_first = new("orders", 0);
    private static readonly TopicPartition s_second = new("orders", 1);
    private static readonly TopicPartition s_missingPartition = new("orders", 9);
    private static readonly TopicPartition s_missingTopic = new("missing", 0);
    private static readonly Optional<NewPartitionReassignment> s_toBroker = NewPartitionReassignment.ToReplicas(0);
    private static readonly Optional<NewPartitionReassignment> s_toMissingBroker = NewPartitionReassignment.ToReplicas(99);
    private static readonly Optional<NewPartitionReassignment> s_cancel = Optional.None<NewPartitionReassignment>();

    [Test]
    [Arguments(ElectionType.Preferred)]
    [Arguments(ElectionType.Unclean)]
    public async Task ElectLeaders_MixedPartitions_ReportsEachResult(ElectionType electionType)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        IReadOnlyDictionary<TopicPartition, ElectLeadersResultInfo> results =
            await admin.ElectLeadersAsync(electionType, [s_missingTopic, s_first, s_missingPartition]);

        await Assert.That(results).Count().IsEqualTo(3);
        await Assert.That(results[s_first].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[s_first].ErrorMessage).IsNull();
        await Assert.That(results[s_missingTopic].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(results[s_missingTopic].ErrorMessage).IsEqualTo("No such topic as missing");
        await Assert.That(results[s_missingPartition].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(results[s_missingPartition].ErrorMessage).IsEqualTo("No such partition as orders-9");
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["orders"]);
    }

    [Test]
    public async Task AlterReassignments_ExistingPartitionsAndBroker_Succeeds()
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());

        await admin.AlterPartitionReassignmentsAsync(Reassign((s_first, s_toBroker), (s_second, s_toBroker)));
    }

    [Test]
    public async Task AlterReassignments_MissingTopicOrPartition_Throws()
    {
        await AssertReassignmentFailsAsync(ErrorCode.UnknownTopicOrPartition, s_missingTopic, (s_missingTopic, s_toBroker));
        await AssertReassignmentFailsAsync(ErrorCode.UnknownTopicOrPartition, s_missingPartition, (s_missingPartition, s_toBroker));
        await AssertReassignmentFailsAsync(ErrorCode.UnknownTopicOrPartition, s_missingTopic, (s_missingTopic, s_toMissingBroker));
        await AssertReassignmentFailsAsync(ErrorCode.UnknownTopicOrPartition, s_missingTopic, (s_missingTopic, s_cancel));
    }

    [Test]
    public async Task AlterReassignments_InvalidReplicas_Throws()
    {
        await AssertReassignmentFailsAsync(ErrorCode.InvalidReplicaAssignment, s_first, (s_first, s_toMissingBroker));
        await AssertReassignmentFailsAsync(
            ErrorCode.InvalidReplicaAssignment, s_first, (s_first, NewPartitionReassignment.ToReplicas(0, 99)));
        await AssertReassignmentFailsAsync(
            ErrorCode.InvalidReplicaAssignment, s_first, (s_first, NewPartitionReassignment.ToReplicas(0, 0)));
        await AssertReassignmentFailsAsync(
            ErrorCode.InvalidReplicaAssignment, s_first, (s_first, NewPartitionReassignment.ToReplicas(-1)));
    }

    [Test]
    public async Task AlterReassignments_CancelWithoutReassignment_Throws()
    {
        await AssertReassignmentFailsAsync(ErrorCode.NoReassignmentInProgress, s_first, (s_first, s_cancel));
        await AssertReassignmentFailsAsync(
            ErrorCode.NoReassignmentInProgress, s_first, (s_first, NewPartitionReassignment.ToReplicas()));
    }

    [Test]
    public async Task AlterReassignments_MixedPartitions_ThrowsTheErrorTheRealClientReports()
    {
        await AssertReassignmentFailsAsync(
            ErrorCode.UnknownTopicOrPartition, s_missingTopic, (s_first, s_toBroker), (s_missingTopic, s_toBroker));

        // The real client retries a missing partition, so an error that it cannot retry wins in either order.
        await AssertReassignmentFailsAsync(
            ErrorCode.InvalidReplicaAssignment, s_second, (s_missingTopic, s_toBroker), (s_second, s_toMissingBroker));
        await AssertReassignmentFailsAsync(
            ErrorCode.InvalidReplicaAssignment, s_second, (s_second, s_toMissingBroker), (s_missingTopic, s_toBroker));

        // The real client sends the partitions of a topic in order, so partition 0 is reported first.
        await AssertReassignmentFailsAsync(
            ErrorCode.InvalidReplicaAssignment, s_first, (s_second, s_cancel), (s_first, s_toMissingBroker));
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = true });
        cluster.CreateTopic("orders", 2);
        return cluster;
    }

    private static Dictionary<TopicPartition, Optional<NewPartitionReassignment>> Reassign(
        params (TopicPartition Partition, Optional<NewPartitionReassignment> Reassignment)[] items)
    {
        return items.ToDictionary(static item => item.Partition, static item => item.Reassignment);
    }

    private static async Task AssertReassignmentFailsAsync(
        ErrorCode expectedError,
        TopicPartition expectedPartition,
        params (TopicPartition Partition, Optional<NewPartitionReassignment> Reassignment)[] items)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? failure = await Assert.ThrowsAsync<KafkaException>(() =>
            admin.AlterPartitionReassignmentsAsync(Reassign(items)).AsTask());

        await Assert.That(failure!.ErrorCode).IsEqualTo(expectedError);
        await Assert.That(failure.Message).Contains($"{expectedPartition.Topic}-{expectedPartition.Partition}:");
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["orders"]);
    }
}
