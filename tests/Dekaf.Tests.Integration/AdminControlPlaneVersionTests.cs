using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

[Category("Admin")]
public sealed class AdminControlPlaneVersionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    // ListConfigResources v1 (typed resource filtering) only exists from Kafka 4.1;
    // 4.0 brokers expose ListClientMetricsResources (API key 74) at v0 only.
    [Test]
    [SupportsKafka(410)]
    public async Task ListConfigResourcesAsync_V1Broker_ReturnsTypedBrokerResources()
    {
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();

        IReadOnlyList<ConfigResourceListing> resources = await admin.ListConfigResourcesAsync(new ListConfigResourcesOptions
        {
            ResourceTypes = [ConfigResourceType.Broker]
        });

        await Assert.That(resources).IsNotEmpty();
        await Assert.That(resources.All(static resource => resource.Type == ConfigResourceType.Broker)).IsTrue();

        IReadOnlyList<ClientMetricsResourceListing> clientMetricsResources = await admin.ListClientMetricsResourcesAsync();
        await Assert.That(clientMetricsResources).IsNotNull();
    }

    [Test]
    public async Task DescribeConsumerGroupsAsync_V6MissingGroup_SurfacesGroupIdNotFound(CancellationToken cancellationToken)
    {
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        string missingGroupId = $"missing-group-{Guid.NewGuid():N}";
        await WaitForGroupCoordinatorAsync(admin, missingGroupId, cancellationToken);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DescribeConsumerGroupsAsync([missingGroupId], cancellationToken));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(exception.GroupId).IsEqualTo(missingGroupId);
    }

    [Test]
    public async Task DescribeConsumerGroupsAsync_MissingGroupAmongExisting_FailsTheCall(CancellationToken cancellationToken)
    {
        // InMemoryConsumerGroupAdminTests expects the same results from the in-memory admin client.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string existing = $"existing-group-{Guid.NewGuid():N}";
        string missing = $"missing-group-{Guid.NewGuid():N}";
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, existing, cancellationToken);
        await WaitForGroupCoordinatorAsync(admin, missing, cancellationToken);
        await admin.AlterConsumerGroupOffsetsAsync(existing, [new(topic, 0, 0)], cancellationToken);

        IReadOnlyDictionary<string, GroupDescription> groups = await admin.DescribeConsumerGroupsAsync([existing], cancellationToken);
        await Assert.That(groups[existing].State).IsEqualTo("Empty");

        // One missing group fails the whole call, whatever the request order.
        foreach (string[] groupIds in new string[][] { [existing, missing], [missing, existing] })
        {
            GroupException? mixed = await Assert.ThrowsAsync<GroupException>(async () =>
                await admin.DescribeConsumerGroupsAsync(groupIds, cancellationToken));
            await Assert.That(mixed!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
            await Assert.That(mixed.GroupId).IsEqualTo(missing);
        }

        await admin.DeleteConsumerGroupsAsync([existing], cancellationToken);
        GroupException? deleted = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DescribeConsumerGroupsAsync([existing], cancellationToken));
        await Assert.That(deleted!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(deleted.GroupId).IsEqualTo(existing);
    }
}
