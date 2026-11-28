using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// WaitForTopicsAsync lets the loser of a concurrent CreateTopicsAsync wait for the winner's topic (#4190).
/// </summary>
[Category("Admin")]
public sealed class AdminTopicReadinessTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Timeout(120_000)]
    public async Task WaitForTopicsAsync_AfterConcurrentCreate_EveryCallerSeesTheTopic(CancellationToken cancellationToken)
    {
        string[] topics = Enumerable.Range(0, 5)
            .Select(_ => "concurrent-create-" + Guid.NewGuid().ToString("N"))
            .ToArray();

        Task[] provisioning = topics
            .SelectMany(topic => new[] { CreateOrWaitAsync(topic, cancellationToken), CreateOrWaitAsync(topic, cancellationToken) })
            .ToArray();
        await Task.WhenAll(provisioning).ConfigureAwait(false);

        await using IAdminClient inspection = KafkaContainer.CreateAdminClient();
        IReadOnlyDictionary<string, TopicDescription> descriptions = await inspection.DescribeTopicsAsync(topics, cancellationToken).ConfigureAwait(false);
        foreach (string topic in topics)
        {
            await Assert.That(descriptions[topic].Partitions.Count).IsEqualTo(3);
        }

        await inspection.DeleteTopicsAsync(topics, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    [Test]
    [Timeout(120_000)]
    public async Task WaitForTopicsAsync_MissingTopic_TimesOutWithoutCreatingIt(CancellationToken cancellationToken)
    {
        string topic = "missing-topic-" + Guid.NewGuid().ToString("N");
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();

        KafkaTimeoutException? error = await Assert.ThrowsAsync<KafkaTimeoutException>(() => admin.WaitForTopicsAsync(
            [topic],
            new WaitForTopicsOptions { TimeoutMs = 2_000 },
            cancellationToken).AsTask());

        await Assert.That(error!.InnerException).IsTypeOf<KafkaException>();
        IReadOnlyList<TopicListing> listings = await admin.ListTopicsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(listings.Any(listing => listing.Name == topic)).IsFalse();
    }

    private async Task CreateOrWaitAsync(string topic, CancellationToken cancellationToken)
    {
        await using IAdminClient admin = KafkaContainer.CreateAdminClient();
        try
        {
            await admin.CreateTopicsAsync(
                [new NewTopic { Name = topic, NumPartitions = 3, ReplicationFactor = 1 }],
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (KafkaException error) when (error.ErrorCode == ErrorCode.TopicAlreadyExists)
        {
            await admin.WaitForTopicsAsync([topic], cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // A fresh client, like the issue's inspection client, must see the topic too.
        await using IAdminClient inspection = KafkaContainer.CreateAdminClient();
        await inspection.WaitForTopicsAsync([topic], cancellationToken: cancellationToken).ConfigureAwait(false);
        IReadOnlyList<TopicListing> listings = await inspection.ListTopicsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(listings.Any(listing => listing.Name == topic)).IsTrue();
    }
}
