using DotNet.Testcontainers.Configurations;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Integration;

[Category("Retry")]
public sealed class OutboxDynamoDbStartupTests
{
    [Test]
    public async Task DynamoDbLocal_HttpReadinessIsBounded()
    {
        WaitStrategy readiness = DynamoDbLocalContainer.CreateReadinessStrategy().Build().Last();

        await Assert.That(readiness.Timeout).IsEqualTo(TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task DynamoDbLocal_StartupTimeout_CleansUpBeforeRetry()
    {
        var events = new List<string>();

        await ContainerStartupRetry.RunAsync(
            () =>
            {
                events.Add("start");
                return events.Count == 1 ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
            },
            () =>
            {
                events.Add("cleanup");
                return ValueTask.CompletedTask;
            },
            DynamoDbLocalContainer.IsTransientStartFailure,
            static _ => Task.CompletedTask);

        await Assert.That(events).IsEquivalentTo(["start", "cleanup", "start"], StringComparer.Ordinal, CollectionOrdering.Matching);
    }
}
