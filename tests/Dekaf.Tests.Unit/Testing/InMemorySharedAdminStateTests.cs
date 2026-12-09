using Dekaf.Admin;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemorySharedAdminStateTests
{
    private const string ConsumerByteRate = "consumer_byte_rate";
    private const string ProducerByteRate = "producer_byte_rate";
    private const string Feature = "metadata.version";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClientQuotas_AreSharedByAdminClientsOfOneCluster(bool detailed)
    {
        var cluster = new InMemoryKafkaCluster();
        var first = new InMemoryAdminClient(cluster);
        await using var second = new InMemoryAdminClient(cluster);
        await using var otherCluster = new InMemoryAdminClient(new InMemoryKafkaCluster());
        var alice = ClientQuotaEntity.ForUser("alice");

        await AlterQuotaAsync(first, ClientQuotaAlteration.Set(alice, ConsumerByteRate, 1024), detailed);
        await first.DisposeAsync();

        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> quotas =
            await second.DescribeClientQuotasAsync(ClientQuotaFilter.All());
        await Assert.That(quotas).Count().IsEqualTo(1);
        await Assert.That(quotas[alice][ConsumerByteRate]).IsEqualTo(1024);
        await Assert.That(await otherCluster.DescribeClientQuotasAsync(ClientQuotaFilter.All())).IsEmpty();

        await AlterQuotaAsync(second, ClientQuotaAlteration.Remove(alice, ConsumerByteRate), detailed);

        await using var third = new InMemoryAdminClient(cluster);
        await Assert.That(await third.DescribeClientQuotasAsync(ClientQuotaFilter.All())).IsEmpty();
    }

    [Test]
    public async Task DelegationTokens_AreSharedByAdminClientsOfOneCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        var first = new InMemoryAdminClient(cluster);
        await using var second = new InMemoryAdminClient(cluster);
        await using var third = new InMemoryAdminClient(cluster);
        await using var otherCluster = new InMemoryAdminClient(new InMemoryKafkaCluster());

        DelegationToken token = await first.CreateDelegationTokenAsync();
        await first.DisposeAsync();

        IReadOnlyList<DelegationToken> described = await second.DescribeDelegationTokensAsync();
        await Assert.That(described).Count().IsEqualTo(1);
        await Assert.That(described[0].TokenId).IsEqualTo(token.TokenId);
        await Assert.That(await otherCluster.DescribeDelegationTokensAsync()).IsEmpty();

        DateTimeOffset renewed = await second.RenewDelegationTokenAsync(token.Hmac, TimeSpan.FromMinutes(5));
        await Assert.That((await third.DescribeDelegationTokensAsync())[0].ExpiryTimestamp).IsEqualTo(renewed);

        DateTimeOffset expired = await third.ExpireDelegationTokenAsync(token.Hmac, TimeSpan.Zero);
        await Assert.That((await second.DescribeDelegationTokensAsync())[0].ExpiryTimestamp).IsEqualTo(expired);

        await third.ExpireDelegationTokenAsync(token.Hmac);
        await Assert.That(await second.DescribeDelegationTokensAsync()).IsEmpty();
    }

    [Test]
    public async Task FinalizedFeatures_AreSharedByAdminClientsOfOneCluster()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions
        {
            SupportedFeatures = new Dictionary<string, FeatureVersionRange> { [Feature] = new(7, 19) }
        });
        var first = new InMemoryAdminClient(cluster);
        await using var second = new InMemoryAdminClient(cluster);
        await using var otherCluster = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await UpdateFeatureAsync(first, Feature, 17);
        FeatureMetadata updated = await first.DescribeFeaturesAsync();
        await first.DisposeAsync();

        FeatureMetadata described = await second.DescribeFeaturesAsync();
        await Assert.That(described.FinalizedFeatures).Count().IsEqualTo(1);
        await Assert.That(described.FinalizedFeatures[Feature]).IsEqualTo(new FeatureVersionRange(17, 17));
        await Assert.That(described.FinalizedFeaturesEpoch).IsEqualTo(updated.FinalizedFeaturesEpoch);

        await UpdateFeatureAsync(second, Feature, 18);
        FeatureMetadata next = await second.DescribeFeaturesAsync();
        await Assert.That(next.FinalizedFeaturesEpoch).IsEqualTo(updated.FinalizedFeaturesEpoch + 1);

        FeatureMetadata other = await otherCluster.DescribeFeaturesAsync();
        await Assert.That(other.FinalizedFeatures).IsEmpty();
        await Assert.That(other.FinalizedFeaturesEpoch).IsEqualTo(-1);
    }

    [Test]
    public async Task ConcurrentChangesFromTwoClients_AreAllKept()
    {
        const int ChangesPerClient = 100;
        string[] names = ["first", "second"];
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions
        {
            SupportedFeatures = names
                .SelectMany(static name => Enumerable.Range(0, ChangesPerClient).Select(index => $"{name}-{index}"))
                .ToDictionary(static feature => feature, static _ => new FeatureVersionRange(0, 1))
        });
        await using var first = new InMemoryAdminClient(cluster);
        await using var second = new InMemoryAdminClient(cluster);
        using var start = new Barrier(2);

        await Task.WhenAll(
            Task.Run(() => ChangeAsync(first, names[0], ConsumerByteRate, detailed: false)),
            Task.Run(() => ChangeAsync(second, names[1], ProducerByteRate, detailed: true)));

        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> quotas =
            await first.DescribeClientQuotasAsync(ClientQuotaFilter.All());
        await Assert.That(quotas).Count().IsEqualTo(ChangesPerClient);
        await Assert.That(quotas.Values.All(static quota => quota.Count == 2)).IsTrue();
        await Assert.That(await first.DescribeDelegationTokensAsync()).Count().IsEqualTo(2 * ChangesPerClient);
        FeatureMetadata features = await first.DescribeFeaturesAsync();
        await Assert.That(features.FinalizedFeatures).Count().IsEqualTo(2 * ChangesPerClient);
        await Assert.That(features.FinalizedFeaturesEpoch).IsEqualTo((2 * ChangesPerClient) - 1L);

        async Task ChangeAsync(InMemoryAdminClient admin, string name, string quotaKey, bool detailed)
        {
            start.SignalAndWait();
            for (int index = 0; index < ChangesPerClient; index++)
            {
                // Both clients change the same entities, each with its own quota key.
                var entity = ClientQuotaEntity.ForUser($"user-{index}");
                await AlterQuotaAsync(admin, ClientQuotaAlteration.Set(entity, quotaKey, index + 1), detailed);
                await admin.CreateDelegationTokenAsync();
                await UpdateFeatureAsync(admin, $"{name}-{index}", 1);
                _ = await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All());
                _ = await admin.DescribeDelegationTokensAsync();
                _ = await admin.DescribeFeaturesAsync();
            }
        }
    }

    private static async Task AlterQuotaAsync(
        InMemoryAdminClient admin,
        ClientQuotaAlteration alteration,
        bool detailed)
    {
        if (!detailed)
        {
            await admin.AlterClientQuotasAsync([alteration]);
            return;
        }

        IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results =
            await admin.AlterClientQuotasDetailedAsync([alteration]);
        await Assert.That(results[alteration.Entity].IsSuccess).IsTrue();
    }

    private static async Task UpdateFeatureAsync(InMemoryAdminClient admin, string feature, short level)
    {
        await admin.UpdateFeaturesAsync(new Dictionary<string, FeatureUpdate>
        {
            [feature] = new() { MaxVersionLevel = level }
        });
    }
}
