using System.Reflection;

namespace Dekaf.Tests.Integration;

[Category("Retry")]
public sealed class KafkaFixtureParallelLimitTests
{
    [Test]
    public async Task KafkaIntegrationTest_LimitsSharedFixtureTestsToEight()
    {
        ParallelLimiterAttribute<KafkaFixtureParallelLimit>? limiter =
            typeof(KafkaIntegrationTest).GetCustomAttribute<ParallelLimiterAttribute<KafkaFixtureParallelLimit>>();

        await Assert.That(limiter).IsNotNull();
        await Assert.That(new KafkaFixtureParallelLimit().Limit).IsEqualTo(8);
    }
}
