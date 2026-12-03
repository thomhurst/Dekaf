using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Base class for integration tests that require a Kafka container.
/// The <see cref="KafkaTestContainer"/> instance is shared across all tests in the session via TUnit's ClassDataSource.
/// Derived classes receive the container through their own primary constructor parameter.
/// The broker version is selected via the <c>KAFKA_TEST_IMAGE_TAG</c> environment variable
/// (see <see cref="KafkaContainerDefault"/>); the NuGet release gate sweeps all
/// supported versions while PR CI runs the current release only.
/// </summary>
[ClassDataSource<KafkaContainerDefault>(Shared = SharedType.PerTestSession)]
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

    protected static async Task WaitForGroupCoordinatorAsync(
        IAdminClient admin, string group, CancellationToken cancellationToken)
    {
        // Topic creation only establishes topic readiness. A new group's offsets
        // partition can still be loading when the first group operation starts.
        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readiness.CancelAfter(TimeSpan.FromSeconds(30));
        KafkaException? lastFailure = null;
        try
        {
            while (true)
            {
                try
                {
                    IReadOnlyDictionary<string, GroupDescription> groups = await admin.DescribeConsumerGroupsAsync([group], readiness.Token);
                    if (!groups.ContainsKey(group))
                    {
                        throw new InvalidOperationException($"Coordinator description omitted group '{group}'.");
                    }

                    return;
                }
                catch (GroupException exception) when (exception.ErrorCode == Protocol.ErrorCode.GroupIdNotFound)
                {
                    // A missing fresh group is expected once its coordinator is ready.
                    return;
                }
                catch (KafkaException exception) when (exception.IsRetriable && exception.ErrorCode is
                    Protocol.ErrorCode.CoordinatorNotAvailable or Protocol.ErrorCode.CoordinatorLoadInProgress or Protocol.ErrorCode.NotCoordinator)
                {
                    lastFailure = exception;
                }

                await Task.Delay(100, readiness.Token);
            }
        }
        catch (OperationCanceledException) when (readiness.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Group coordinator for '{group}' did not become ready within 30 seconds.", lastFailure);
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
