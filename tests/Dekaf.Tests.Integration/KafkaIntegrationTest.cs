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

    /// <summary>Synchronizes the assignment, as a read does, until <paramref name="wait"/> completes.</summary>
    protected static async Task SyncUntilAsync(KafkaConsumer<string, string> consumer, Task wait, CancellationToken cancellationToken)
    {
        while (!wait.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await consumer.EnsureAssignmentAsync(cancellationToken);
            await Task.WhenAny(wait, Task.Delay(50, cancellationToken));
        }

        await wait;
    }

    /// <summary>
    /// Reads from <paramref name="consumer"/> until <paramref name="wait"/> completes, then returns
    /// its result. Rebalance callbacks run only inside a read, so a test that waits for one on a
    /// member must keep that member reading, as an application's consume loop does.
    /// </summary>
    protected static async Task<T> ReadUntilAsync<TKey, TValue, T>(
        IKafkaConsumer<TKey, TValue> consumer,
        Task<T> wait,
        CancellationToken cancellationToken = default)
    {
        while (!wait.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        return await wait;
    }

    /// <inheritdoc cref="ReadUntilAsync{TKey, TValue, T}(IKafkaConsumer{TKey, TValue}, Task{T}, CancellationToken)"/>
    protected static Task ReadUntilAsync<TKey, TValue>(
        IKafkaConsumer<TKey, TValue> consumer,
        Task wait,
        CancellationToken cancellationToken = default)
    {
        return ReadUntilAsync(consumer, CompleteAsync(wait), cancellationToken);

        static async Task<bool> CompleteAsync(Task wait)
        {
            await wait;
            return true;
        }
    }

    /// <summary>
    /// Reads from <paramref name="consumer"/> until <paramref name="condition"/> holds or
    /// <paramref name="timeout"/> passes. See <see cref="ReadUntilAsync{TKey, TValue, T}(IKafkaConsumer{TKey, TValue}, Task{T}, CancellationToken)"/>.
    /// </summary>
    protected static async Task ReadUntilAsync<TKey, TValue>(
        IKafkaConsumer<TKey, TValue> consumer,
        Func<bool> condition,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        while (!condition())
        {
            if (deadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"Condition was not met within {timeout} while reading.");
            }

            await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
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
