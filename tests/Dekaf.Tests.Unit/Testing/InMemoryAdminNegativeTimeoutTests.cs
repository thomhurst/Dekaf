using Dekaf.Admin;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The real admin client rejects a negative timeout before it sends anything, so the in-memory client must too.
/// </summary>
public sealed class InMemoryAdminNegativeTimeoutTests
{
    private const string Topic = "orders";
    private const string Group = "group";
    private const string ConfigName = "retention.ms";
    private const string Feature = "metadata.version";
    private const string Quota = "producer_byte_rate";
    private static readonly TopicPartition s_partition = new(Topic, 0);
    private static readonly ConfigResource s_resource = ConfigResource.Topic(Topic);

    private static readonly Dictionary<string, Func<IAdminClient, Guid, int, Task>> s_operations = new(StringComparer.Ordinal)
    {
        ["CreateTopics"] = static (admin, _, timeoutMs) => admin.CreateTopicsAsync(
            [new NewTopic { Name = "created", NumPartitions = 1, ReplicationFactor = 1 }],
            new CreateTopicsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["DeleteTopicsByName"] = static (admin, _, timeoutMs) => admin.DeleteTopicsAsync(
            [Topic], new DeleteTopicsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["DeleteTopicsById"] = static (admin, topicId, timeoutMs) => ((ITopicIdAdminClient)admin).DeleteTopicsAsync(
            [topicId], new DeleteTopicsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["UpdateFeatures"] = static (admin, _, timeoutMs) => admin.UpdateFeaturesAsync(
            new Dictionary<string, FeatureUpdate> { [Feature] = new() { MaxVersionLevel = 17 } },
            new UpdateFeaturesOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["ListConsumerGroups"] = static (admin, _, timeoutMs) => admin.ListConsumerGroupsAsync(
            new ListConsumerGroupsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["AlterPartitionReassignments"] = static (admin, _, timeoutMs) => admin.AlterPartitionReassignmentsAsync(
            new Dictionary<TopicPartition, Optional<NewPartitionReassignment>> { [s_partition] = NewPartitionReassignment.ToReplicas(0) },
            new AlterPartitionReassignmentsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["ListPartitionReassignments"] = static (admin, _, timeoutMs) => admin.ListPartitionReassignmentsAsync(
            [s_partition], new ListPartitionReassignmentsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["DescribeUserScramCredentials"] = static (admin, _, timeoutMs) => admin.DescribeUserScramCredentialsAsync(
            ["alice"], new DescribeUserScramCredentialsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["AlterUserScramCredentials"] = static (admin, _, timeoutMs) => admin.AlterUserScramCredentialsAsync(
            [], new AlterUserScramCredentialsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["DescribeConfigs"] = static (admin, _, timeoutMs) => admin.DescribeConfigsAsync(
            [s_resource], new DescribeConfigsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["AlterConfigs"] = static (admin, _, timeoutMs) => admin.AlterConfigsAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>
            {
                [s_resource] = [new ConfigEntry { Name = ConfigName, Value = "1234" }]
            },
            new AlterConfigsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["IncrementalAlterConfigs"] = static (admin, _, timeoutMs) => admin.IncrementalAlterConfigsAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>> { [s_resource] = [ConfigAlter.Set(ConfigName, "1234")] },
            new IncrementalAlterConfigsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["CreateAcls"] = static (admin, _, timeoutMs) => admin.CreateAclsAsync(
            [AclBinding.Allow(ResourcePattern.Topic(Topic), "User:alice", AclOperation.Read)],
            new CreateAclsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["DeleteAcls"] = static (admin, _, timeoutMs) => admin.DeleteAclsAsync(
            [AclBindingFilter.MatchAll()], new DeleteAclsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["DescribeAcls"] = static (admin, _, timeoutMs) => admin.DescribeAclsAsync(
            AclBindingFilter.MatchAll(), new DescribeAclsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["DeleteConsumerGroupOffsets"] = static (admin, _, timeoutMs) => admin.DeleteConsumerGroupOffsetsAsync(
            Group, [s_partition], new DeleteConsumerGroupOffsetsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["ListOffsets"] = static (admin, _, timeoutMs) => admin.ListOffsetsAsync(
            [new TopicPartitionOffsetSpec { TopicPartition = s_partition, Spec = OffsetSpec.Latest }],
            new ListOffsetsOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["ElectLeaders"] = static (admin, _, timeoutMs) => admin.ElectLeadersAsync(
            ElectionType.Preferred, [s_partition], new ElectLeadersOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["AddRaftVoter"] = static (admin, _, timeoutMs) => admin.AddRaftVoterAsync(
            1,
            Guid.NewGuid(),
            [new RaftVoterEndpoint { Name = "CONTROLLER", Host = "localhost", Port = 9093 }],
            new AddRaftVoterOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["DescribeClientQuotas"] = static (admin, _, timeoutMs) => admin.DescribeClientQuotasAsync(
            ClientQuotaFilter.All(), new DescribeClientQuotasOptions { TimeoutMs = timeoutMs }).AsTask(),
        ["AlterClientQuotas"] = static (admin, _, timeoutMs) => admin.AlterClientQuotasAsync(
            [ClientQuotaAlteration.Set(ClientQuotaEntity.ForUser("alice"), Quota, 1024)],
            new AlterClientQuotasOptions { TimeoutMs = timeoutMs }).AsTask()
    };

    public static IEnumerable<string> Operations()
    {
        return s_operations.Keys;
    }

    [Test]
    [MethodDataSource(nameof(Operations))]
    public async Task NegativeTimeout_ThrowsLikeRealClient(string operation)
    {
        await using var real = new AdminClient(new AdminClientOptions { BootstrapServers = ["localhost:1"] });
        await using var inMemory = new InMemoryAdminClient(new InMemoryKafkaCluster());
        var topicId = Guid.NewGuid();

        ArgumentOutOfRangeException? expected = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => s_operations[operation](real, topicId, -1));
        ArgumentOutOfRangeException? actual = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => s_operations[operation](inMemory, topicId, -1));

        await Assert.That(expected!.ActualValue).IsEqualTo(-1);
        await Assert.That(actual!.ActualValue).IsEqualTo(-1);
    }

    [Test]
    [MethodDataSource(nameof(Operations))]
    public async Task NegativeTimeout_ChangesNothingAndKeepsScriptedFault(string operation)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        cluster.CreateTopic(Topic, 1);
        await admin.AlterConsumerGroupOffsetsAsync(Group, [new TopicPartitionOffset(Topic, 0, 0)]);
        Guid topicId = (await admin.DescribeTopicsAsync([Topic]))[Topic].TopicId;

        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s_operations[operation](admin, topicId, -1));

        await Assert.That(cluster.ListTopics()).IsEquivalentTo([Topic]);
        await Assert.That((await admin.DescribeFeaturesAsync()).FinalizedFeatures).IsEmpty();
        await Assert.That(await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All())).IsEmpty();
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync(Group)).ContainsKey(s_partition);
        IReadOnlyList<ConfigEntry> configs = (await admin.DescribeConfigsAsync([s_resource]))[s_resource];
        await Assert.That(configs.Any(static entry => entry.Name == ConfigName && entry.Value == "1234")).IsFalse();

        var failure = new InvalidOperationException("blocked");
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.Admin), failure);

        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s_operations[operation](admin, topicId, -1));
        await Assert.That(cluster.FaultPlan.Count).IsEqualTo(1);

        // Zero is not negative: the call passes validation and reaches the fault.
        InvalidOperationException? actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => s_operations[operation](admin, topicId, 0));
        await Assert.That(actual).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task DeleteTopicsById_NoIds_IgnoresNegativeTimeoutLikeRealClient()
    {
        await using var real = new AdminClient(new AdminClientOptions { BootstrapServers = ["localhost:1"] });
        await using var inMemory = new InMemoryAdminClient(new InMemoryKafkaCluster());
        var options = new DeleteTopicsOptions { TimeoutMs = -1 };

        await real.DeleteTopicsAsync(Array.Empty<Guid>(), options);
        await inMemory.DeleteTopicsAsync(Array.Empty<Guid>(), options);
    }
}
