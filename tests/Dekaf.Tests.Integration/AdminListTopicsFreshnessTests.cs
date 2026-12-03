using Dekaf.Admin;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// ListTopicsAsync and DescribeTopicsAsync inspect current broker metadata.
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
    public async Task DescribeTopicsAsync_ByDefault_DoesNotCreateMissingTopic(CancellationToken cancellationToken)
    {
        // This broker allows auto-creation, so a named lookup can create the topic if the client requests it.
        string topic = "no-auto-create-" + Guid.NewGuid().ToString("N");
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .Build();

        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], cancellationToken).ConfigureAwait(false);
        await Assert.That(descriptions[topic].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);

        await using IAdminClient inspection = KafkaContainer.CreateAdminClient();
        IReadOnlyList<TopicListing> listings = await inspection.ListTopicsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(listings.Any(listing => listing.Name == topic)).IsFalse();
    }

    [Test]
    [Timeout(120_000)]
    public async Task DescribeTopicsAsync_ExplicitOptIn_CreatesMissingTopic(CancellationToken cancellationToken)
    {
        string topic = "describe-auto-create-" + Guid.NewGuid().ToString("N");
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAllowAutoTopicCreation(true)
            .Build();

        await admin.DescribeTopicsAsync([topic], cancellationToken).ConfigureAwait(false);
        // Kafka can return before the new topic has a leader.
        await admin.WaitForTopicsAsync([topic], cancellationToken: cancellationToken).ConfigureAwait(false);
        await admin.DeleteTopicsAsync([topic], cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
