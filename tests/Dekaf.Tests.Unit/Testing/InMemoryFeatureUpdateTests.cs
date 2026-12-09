using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The expected results were recorded with the real admin client against Kafka 4.4.0.
/// </summary>
public sealed class InMemoryFeatureUpdateTests
{
    private const string ShareVersion = "share.version";
    private const string GroupVersion = "group.version";
    private const string MetadataVersion = "metadata.version";
    private const string UnknownFeature = "no.such.feature";

    [Test]
    [Arguments(UnknownFeature, 1, FeatureUpgradeType.Upgrade)]
    [Arguments(UnknownFeature, 0, FeatureUpgradeType.SafeDowngrade)]
    [Arguments(ShareVersion, 99, FeatureUpgradeType.Upgrade)]
    [Arguments(ShareVersion, -1, FeatureUpgradeType.SafeDowngrade)]
    [Arguments(ShareVersion, 0, FeatureUpgradeType.Upgrade)]
    [Arguments(ShareVersion, 2, FeatureUpgradeType.SafeDowngrade)]
    [Arguments(ShareVersion, 2, FeatureUpgradeType.UnsafeDowngrade)]
    [Arguments(GroupVersion, 1, FeatureUpgradeType.SafeDowngrade)]
    [Arguments(MetadataVersion, 0, FeatureUpgradeType.SafeDowngrade)]
    public async Task InvalidUpdate_IsRejectedWithoutChanges(string feature, int level, FeatureUpgradeType type)
    {
        await using InMemoryAdminClient admin = CreateAdmin();
        await admin.UpdateFeaturesAsync(Updates((ShareVersion, 1, FeatureUpgradeType.Upgrade)));
        FeatureMetadata before = await admin.DescribeFeaturesAsync();

        foreach (bool validateOnly in new[] { true, false })
        {
            await AssertInvalidUpdateVersionAsync(admin, Updates((feature, level, type)), validateOnly);
        }

        await AssertUnchangedAsync(admin, before);
    }

    [Test]
    public async Task RejectedUpdate_LeavesTheOtherUpdatesOfTheCallUnapplied()
    {
        await using InMemoryAdminClient admin = CreateAdmin();
        FeatureMetadata before = await admin.DescribeFeaturesAsync();

        await AssertInvalidUpdateVersionAsync(admin, Updates(
            (GroupVersion, 1, FeatureUpgradeType.Upgrade),
            (UnknownFeature, 1, FeatureUpgradeType.Upgrade)));
        await AssertInvalidUpdateVersionAsync(admin, Updates(
            (ShareVersion, 99, FeatureUpgradeType.Upgrade),
            (GroupVersion, 1, FeatureUpgradeType.Upgrade)));

        await AssertUnchangedAsync(admin, before);
    }

    [Test]
    [Arguments(FeatureUpgradeType.SafeDowngrade)]
    [Arguments(FeatureUpgradeType.UnsafeDowngrade)]
    public async Task Downgrade_StoresTheLowerLevelAndLevelZeroRemovesTheFeature(FeatureUpgradeType downgrade)
    {
        await using InMemoryAdminClient admin = CreateAdmin();
        await admin.UpdateFeaturesAsync(Updates((ShareVersion, 2, FeatureUpgradeType.Upgrade)));

        await admin.UpdateFeaturesAsync(Updates((ShareVersion, 1, downgrade)));
        await Assert.That((await admin.DescribeFeaturesAsync()).FinalizedFeatures[ShareVersion])
            .IsEqualTo(new FeatureVersionRange(1, 1));

        await admin.UpdateFeaturesAsync(
            Updates((ShareVersion, 0, downgrade)),
            new UpdateFeaturesOptions { ValidateOnly = true });
        await Assert.That((await admin.DescribeFeaturesAsync()).FinalizedFeatures).ContainsKey(ShareVersion);

        await admin.UpdateFeaturesAsync(Updates((ShareVersion, 0, downgrade)));
        await Assert.That((await admin.DescribeFeaturesAsync()).FinalizedFeatures).IsEmpty();
    }

    [Test]
    [Arguments(FeatureUpgradeType.Upgrade)]
    [Arguments(FeatureUpgradeType.SafeDowngrade)]
    [Arguments(FeatureUpgradeType.UnsafeDowngrade)]
    public async Task UpdateToTheCurrentLevel_SucceedsWithEveryUpgradeType(FeatureUpgradeType type)
    {
        await using InMemoryAdminClient admin = CreateAdmin();
        await admin.UpdateFeaturesAsync(Updates((ShareVersion, 1, FeatureUpgradeType.Upgrade)));

        // Group version is not finalized, so its current level is 0.
        await admin.UpdateFeaturesAsync(Updates((ShareVersion, 1, type), (GroupVersion, 0, type)));

        FeatureMetadata features = await admin.DescribeFeaturesAsync();
        await Assert.That(features.FinalizedFeatures).Count().IsEqualTo(1);
        await Assert.That(features.FinalizedFeatures[ShareVersion]).IsEqualTo(new FeatureVersionRange(1, 1));
    }

    [Test]
    public async Task InvalidArguments_ThrowLikeTheRealClient()
    {
        await using InMemoryAdminClient admin = CreateAdmin();

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            admin.UpdateFeaturesAsync(Updates((" ", 1, FeatureUpgradeType.Upgrade))).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() =>
            admin.UpdateFeaturesAsync(new Dictionary<string, FeatureUpdate> { [ShareVersion] = null! }).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            admin.UpdateFeaturesAsync(Updates((ShareVersion, 1, (FeatureUpgradeType)9))).AsTask());
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            admin.UpdateFeaturesAsync(Updates(), new UpdateFeaturesOptions { TimeoutMs = -1 }).AsTask());
    }

    private static InMemoryAdminClient CreateAdmin()
    {
        return new InMemoryAdminClient(new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions
        {
            SupportedFeatures = new Dictionary<string, FeatureVersionRange>
            {
                [ShareVersion] = new(0, 2),
                [GroupVersion] = new(0, 1),
                [MetadataVersion] = new(7, 33)
            }
        }));
    }

    private static Dictionary<string, FeatureUpdate> Updates(params (string Feature, int Level, FeatureUpgradeType Type)[] updates)
    {
        return updates.ToDictionary(
            static update => update.Feature,
            static update => new FeatureUpdate { MaxVersionLevel = (short)update.Level, UpgradeType = update.Type });
    }

    private static async Task AssertInvalidUpdateVersionAsync(
        InMemoryAdminClient admin,
        Dictionary<string, FeatureUpdate> updates,
        bool validateOnly = false)
    {
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(() =>
            admin.UpdateFeaturesAsync(updates, new UpdateFeaturesOptions { ValidateOnly = validateOnly }).AsTask());
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidUpdateVersion);
    }

    private static async Task AssertUnchangedAsync(InMemoryAdminClient admin, FeatureMetadata before)
    {
        FeatureMetadata after = await admin.DescribeFeaturesAsync();
        await Assert.That(after.FinalizedFeaturesEpoch).IsEqualTo(before.FinalizedFeaturesEpoch);
        await Assert.That(after.FinalizedFeatures).IsEquivalentTo(before.FinalizedFeatures);
    }
}
