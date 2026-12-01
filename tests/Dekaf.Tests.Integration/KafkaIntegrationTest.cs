using Dekaf.Consumer;
using TUnit.Core.Interfaces;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Caps how many <see cref="KafkaIntegrationTest"/>-derived tests run at once against the shared
/// <see cref="KafkaContainerDefault"/> broker.
/// </summary>
/// <remarks>
/// A <c>[ParallelLimiter]</c> is keyed by this type, so the limit is per test process. That is the
/// same as per broker here: every <see cref="KafkaIntegrationTest"/> shares the one
/// <see cref="KafkaContainerDefault"/> instance of the test session, and a process runs a single
/// broker version (<c>KAFKA_TEST_IMAGE_TAG</c>). Tests on other containers do not derive from
/// <see cref="KafkaIntegrationTest"/> and are not limited by it.
/// </remarks>
public sealed class KafkaFixtureParallelLimit : IParallelLimit
{
    // Bounds shared-fixture traffic so unrelated clients cannot consume the broker capacity
    // that transaction, group, and share coordinators need for progress (#1638). CI runners
    // run 8 tests at once, so 8 does not hold them back; the cap matters on machines with
    // more cores, where the session limit is higher.
    public int Limit => 8;
}

/// <summary>
/// Base class for integration tests that require a Kafka container.
/// The <see cref="KafkaTestContainer"/> instance is shared across all tests in the session via TUnit's ClassDataSource.
/// Derived classes receive the container through their own primary constructor parameter.
/// The broker version is selected via the <c>KAFKA_TEST_IMAGE_TAG</c> environment variable
/// (see <see cref="KafkaContainerDefault"/>); the NuGet release gate sweeps all
/// supported versions while PR CI runs the current release only.
/// Derived classes inherit <see cref="KafkaFixtureParallelLimit"/>: a test over the limit waits in
/// TUnit's scheduler, without holding a parallel slot and before its hooks run.
/// </summary>
[ClassDataSource<KafkaContainerDefault>(Shared = SharedType.PerTestSession)]
[ParallelLimiter<KafkaFixtureParallelLimit>]
public abstract class KafkaIntegrationTest(KafkaTestContainer kafkaTestContainer)
{
    public KafkaTestContainer KafkaContainer
    {
        get;
    } = kafkaTestContainer;

    /// <summary>
    /// Polls until a condition is true, replacing fixed <c>Task.Delay</c> waits.
    /// Returns as soon as the condition is met, avoiding unnecessary delays.
    /// </summary>
    protected static async Task<List<ConsumeResult<string, string>>> ConsumeMessagesAsync(
        IKafkaConsumer<string, string> consumer, int count)
    {
        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= count)
            {
                break;
            }
        }

        return messages;
    }

    protected static async Task CommitAndVerifyOffsetsAsync(
        IKafkaConsumer<string, string> consumer,
        List<ConsumeResult<string, string>> messages)
    {
        TopicPartitionOffset[] offsets = messages
            .GroupBy(m => new TopicPartition(m.Topic, m.Partition))
            .Select(g => new TopicPartitionOffset(g.Key.Topic, g.Key.Partition, g.Max(m => m.Offset) + 1))
            .ToArray();

        await consumer.CommitAsync(offsets);

        foreach (TopicPartitionOffset offset in offsets)
        {
            long? committed = await consumer.GetCommittedOffsetAsync(new TopicPartition(offset.Topic, offset.Partition));
            await Assert.That(committed).IsEqualTo(offset.Offset);
        }
    }

    /// <inheritdoc cref="TestWait.WaitForConditionAsync(Func{bool}, TimeSpan, int, string?)"/>
    protected static Task WaitForConditionAsync(
        Func<bool> condition,
        TimeSpan timeout,
        int pollIntervalMs = 100,
        string? description = null)
    {
        return TestWait.WaitForConditionAsync(condition, timeout, pollIntervalMs, description);
    }

    /// <inheritdoc cref="TestWait.WaitForConditionAsync{T}(Func{Task{T}}, Func{T, bool}, int, int, string?)"/>
    protected static Task<T> WaitForConditionAsync<T>(
        Func<Task<T>> check,
        Func<T, bool> condition,
        int maxRetries = 10,
        int initialDelayMs = 500,
        string? description = null)
    {
        return TestWait.WaitForConditionAsync(check, condition, maxRetries, initialDelayMs, description);
    }
}
