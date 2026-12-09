using System.Globalization;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryListConfigResourcesTests
{
    private const string ShareIsolation = "share.isolation.level";

    [Test]
    public async Task WithoutFilter_ListsTopicsGroupsAndBroker()
    {
        await using InMemoryAdminClient admin = await CreateAdminAsync();
        ClusterDescription description = await admin.DescribeClusterAsync();
        string nodeId = description.Nodes[0].NodeId.ToString(CultureInfo.InvariantCulture);
        string[] expected =
        [
            "Topic:audit",
            "Topic:orders",
            "Group:sg",
            $"Broker:{nodeId}",
            $"BrokerLogger:{nodeId}"
        ];

        await Assert.That(Format(await admin.ListConfigResourcesAsync())).IsEquivalentTo(expected);
        await Assert.That(Format(await admin.ListConfigResourcesAsync(new ListConfigResourcesOptions())))
            .IsEquivalentTo(expected);
    }

    [Test]
    [Arguments(new[] { ConfigResourceType.Topic }, new[] { "Topic:audit", "Topic:orders" })]
    [Arguments(new[] { ConfigResourceType.Group }, new[] { "Group:sg" })]
    [Arguments(new[] { ConfigResourceType.Broker }, new[] { "Broker:0" })]
    [Arguments(new[] { ConfigResourceType.BrokerLogger }, new[] { "BrokerLogger:0" })]
    [Arguments(new[] { ConfigResourceType.ClientMetrics }, new string[0])]
    [Arguments(new[] { ConfigResourceType.Group, ConfigResourceType.Broker }, new[] { "Group:sg", "Broker:0" })]
    [Arguments(new[] { ConfigResourceType.Group, ConfigResourceType.Group }, new[] { "Group:sg" })]
    public async Task ResourceTypes_LimitTheResult(ConfigResourceType[] types, string[] expected)
    {
        await using InMemoryAdminClient admin = await CreateAdminAsync();

        await Assert.That(await ListAsync(admin, types)).IsEquivalentTo(expected);
    }

    [Test]
    public async Task UnsupportedResourceType_ThrowsUnsupportedVersion()
    {
        await using InMemoryAdminClient admin = await CreateAdminAsync();

        KafkaException? exception = await Assert.That(async () =>
            await ListAsync(admin, ConfigResourceType.Group, ConfigResourceType.Unknown)).Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedVersion);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Group_IsNotListedAfterItsLastSettingIsRemoved(bool replace)
    {
        await using InMemoryAdminClient admin = await CreateAdminAsync();
        ConfigResource group = Group("sg");

        if (replace)
        {
            await admin.AlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>> { [group] = [] });
        }
        else
        {
            await AlterAsync(admin, group, ConfigAlter.Delete(ShareIsolation));
        }

        await Assert.That(await ListAsync(admin, ConfigResourceType.Group)).IsEmpty();
    }

    [Test]
    public async Task Group_IsListedWhenItsSettingEqualsTheDefault()
    {
        await using InMemoryAdminClient admin = await CreateAdminAsync();

        await AlterAsync(admin, Group("default"), ConfigAlter.Set(ShareIsolation, "read_uncommitted"));

        await Assert.That(await ListAsync(admin, ConfigResourceType.Group))
            .IsEquivalentTo(["Group:default", "Group:sg"]);
    }

    [Test]
    public async Task DeletedTopic_IsNotListed()
    {
        await using InMemoryAdminClient admin = await CreateAdminAsync();

        await admin.DeleteTopicsAsync(["orders"]);

        await Assert.That(await ListAsync(admin, ConfigResourceType.Topic)).IsEquivalentTo(["Topic:audit"]);
    }

    private static async Task<InMemoryAdminClient> CreateAdminAsync()
    {
        var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());
        await admin.CreateTopicsAsync(
        [
            new NewTopic
            {
                Name = "orders",
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string> { ["retention.ms"] = "1000" }
            },
            new NewTopic { Name = "audit", NumPartitions = 1, ReplicationFactor = 1 }
        ]);
        await AlterAsync(admin, Group("sg"), ConfigAlter.Set(ShareIsolation, "read_committed"));
        return admin;
    }

    private static ConfigResource Group(string name)
    {
        return new ConfigResource { Type = ConfigResourceType.Group, Name = name };
    }

    private static ValueTask AlterAsync(InMemoryAdminClient admin, ConfigResource resource, ConfigAlter change)
    {
        return admin.IncrementalAlterConfigsAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>> { [resource] = [change] });
    }

    private static async Task<string[]> ListAsync(InMemoryAdminClient admin, params ConfigResourceType[] types)
    {
        return Format(await admin.ListConfigResourcesAsync(new ListConfigResourcesOptions { ResourceTypes = types }));
    }

    private static string[] Format(IReadOnlyList<ConfigResourceListing> resources)
    {
        return resources.Select(static resource => $"{resource.Type}:{resource.Name}").ToArray();
    }
}
