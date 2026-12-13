using Dekaf.Admin;

namespace Dekaf.Tests.Integration;

[ClassDataSource<ControllerOnlyKafkaContainer>(Shared = SharedType.PerTestSession)]
[Category("Admin")]
public sealed class ControllerBootstrapIntegrationTests(ControllerOnlyKafkaContainer kafka)
{
    [Test]
    public async Task ControllerBootstrap_AdminWorksWithoutBrokerProcess()
    {
        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapControllers(kafka.BootstrapControllers)
            .WithRetryBackoff(TimeSpan.FromMilliseconds(50))
            .WithRetryBackoffMax(TimeSpan.FromMilliseconds(200))
            .Build();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ClusterDescription cluster = await admin.DescribeClusterAsync(timeout.Token).ConfigureAwait(false);
        ClusterDescriptionSnapshot live = await admin.DescribeClusterAsync(new DescribeClusterOptions(), timeout.Token).ConfigureAwait(false);
        await Assert.That(live.EndpointType).IsEqualTo(Dekaf.Protocol.Messages.DescribeClusterEndpointType.Controller);
        ClusterNodeDescription controller = live.Nodes.Single();
        await Assert.That($"{controller.Host}:{controller.Port}").IsEqualTo(kafka.BootstrapControllers);
        await Assert.That(controller.IsFenced).IsNull();
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await admin.DescribeClusterAsync(new DescribeClusterOptions { IncludeFencedBrokers = true }, timeout.Token));
        MetadataQuorumDescription quorum = await admin.DescribeMetadataQuorumAsync(timeout.Token).ConfigureAwait(false);
        FeatureMetadata features = await admin.DescribeFeaturesAsync(timeout.Token).ConfigureAwait(false);
        FeatureMetadata selectedFeatures = await admin.DescribeFeaturesAsync(
            new DescribeFeaturesOptions { NodeId = cluster.ControllerId }, timeout.Token);
        await Assert.That(selectedFeatures.SupportedFeatures).IsEquivalentTo(features.SupportedFeatures, EqualityComparer<KeyValuePair<string, FeatureVersionRange>>.Default);
        await Assert.That(selectedFeatures.FinalizedFeaturesEpoch).IsGreaterThanOrEqualTo(0);

        await Assert.That(cluster.ControllerId).IsEqualTo(1);
        await Assert.That(cluster.Nodes.Select(static node => node.NodeId)).IsEquivalentTo([1], EqualityComparer<int>.Default);
        await Assert.That(quorum.LeaderId).IsEqualTo(1);
        await Assert.That(features.SupportedFeatures).ContainsKey("metadata.version");
    }
}
