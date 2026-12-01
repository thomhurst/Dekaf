using Dekaf.Admin;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// ListTopicsAsync asks the cluster on every call, and a builder-built admin client can turn off
/// topic auto-creation for its metadata lookups (#4268).
/// </summary>
[Category("Admin")]
public sealed class AdminListTopicsFreshnessTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Timeout(120_000)]
    public async Task ListTopicsAsync_AfterAnotherClientCreatesATopic_IncludesIt(CancellationToken cancellationToken)
    {
        string topic = "list-topics-fresh-" + Guid.NewGuid().ToString("N");
        await using IAdminClient observer = KafkaContainer.CreateAdminClient();

        // Load the observer's metadata before the topic exists, so a cached answer would miss it.
        IReadOnlyList<TopicListing> before = await observer.ListTopicsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(before.Any(listing => listing.Name == topic)).IsFalse();

        await using (IAdminClient creator = KafkaContainer.CreateAdminClient())
        {
            await creator.CreateTopicsAsync(
                [new NewTopic { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await creator.WaitForTopicsAsync([topic], cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<TopicListing> after = await observer.ListTopicsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(after.Any(listing => listing.Name == topic)).IsTrue();

        await observer.DeleteTopicsAsync([topic], cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    [Test]
    [Timeout(120_000)]
    public async Task DescribeTopicsAsync_BuilderDisablesAutoCreation_DoesNotCreateMissingTopic(CancellationToken cancellationToken)
    {
        // The test broker runs with auto.create.topics.enable=true, so only the client setting
        // keeps the describe from creating the topic.
        string topic = "no-auto-create-" + Guid.NewGuid().ToString("N");
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoTopicCreation(false)
            .Build();

        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], cancellationToken).ConfigureAwait(false);
        await Assert.That(descriptions[topic].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);

        await using IAdminClient inspection = KafkaContainer.CreateAdminClient();
        IReadOnlyList<TopicListing> listings = await inspection.ListTopicsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(listings.Any(listing => listing.Name == topic)).IsFalse();
    }
}
