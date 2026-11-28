using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryTopicReadinessTests
{
    [Test]
    public async Task WaitForTopicsAsync_ExistingTopic_Completes()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 3);
        await using var admin = new InMemoryAdminClient(cluster);
        IAdminClient client = admin;

        await client.WaitForTopicsAsync(["orders", "orders"]);
    }

    [Test]
    public async Task WaitForTopicsAsync_TopicCreatedDuringWait_Completes()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        IAdminClient client = admin;

        Task wait = client.WaitForTopicsAsync(["orders"]).AsTask();
        await Assert.That(wait.IsCompleted).IsFalse();
        cluster.CreateTopic("orders");

        await wait;
    }

    [Test]
    public async Task WaitForTopicsAsync_MissingTopic_TimesOutWithoutCreatingIt()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        IAdminClient client = admin;

        KafkaTimeoutException? error = await Assert.ThrowsAsync<KafkaTimeoutException>(() => client.WaitForTopicsAsync(
            ["orders"],
            new WaitForTopicsOptions { TimeoutMs = 50 }).AsTask());

        await Assert.That(error!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(error.InnerException).IsTypeOf<KafkaException>();
        await Assert.That(error.InnerException!.Message).Contains("orders");
        await Assert.That(cluster.ListTopics()).DoesNotContain("orders");
    }

    [Test]
    public async Task WaitForTopicsAsync_InvalidArguments_Throw()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await Assert.ThrowsAsync<ArgumentNullException>(() => admin.WaitForTopicsAsync(null!).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => admin.WaitForTopicsAsync([" "]).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => admin.WaitForTopicsAsync(
            ["orders"], new WaitForTopicsOptions { TimeoutMs = -1 }).AsTask());
        await Assert.ThrowsAsync<KafkaTimeoutException>(() => admin.WaitForTopicsAsync(
            ["orders"], new WaitForTopicsOptions { TimeoutMs = 0 }).AsTask());
        await admin.WaitForTopicsAsync([]);
    }

    [Test]
    public async Task WaitForTopicsAsync_CallerCancellation_Throws()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(() => admin.WaitForTopicsAsync(
            ["orders"], cancellationToken: cancellation.Token).AsTask());

        // The caller's token, not the internal linked timeout token, as AdminClient reports it.
        await Assert.That(exception!.CancellationToken == cancellation.Token).IsTrue();
    }
}
