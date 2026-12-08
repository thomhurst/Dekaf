using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// A consume loop that waits for prefetched data must act on an EOF, a revocation, a diverging
/// epoch or a fetch stop when it is published, not when the wait times out.
/// </summary>
public sealed class ConsumerForegroundWakeTests
{
    private static readonly TopicPartition s_partition = new("topic-a", 0);

    // Far longer than the tests allow, so only a wake can complete a wait.
    private const int FetchMaxWaitMs = 10 * 60 * 1000;

    private static readonly TimeSpan s_testTimeout = TimeSpan.FromSeconds(30);

    public enum Publication
    {
        PartitionEof,
        Revocation,
        DivergingEpoch,
        StopFetching,
    }

    [Test]
    [Arguments(Publication.PartitionEof)]
    [Arguments(Publication.Revocation)]
    [Arguments(Publication.DivergingEpoch)]
    [Arguments(Publication.StopFetching)]
    public async Task Publication_WakesParkedWait(Publication publication)
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        Task<bool> wait = WaitForPrefetchDataAsync(consumer);
        await Assert.That(wait.IsCompleted).IsFalse();

        Publish(consumer, publication);

        await Assert.That(await wait.WaitAsync(s_testTimeout)).IsFalse();
    }

    [Test]
    [Arguments(Publication.PartitionEof)]
    [Arguments(Publication.Revocation)]
    [Arguments(Publication.DivergingEpoch)]
    [Arguments(Publication.StopFetching)]
    public async Task PublicationBeforeWait_CompletesNextWaitOnce(Publication publication)
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        Publish(consumer, publication);

        await Assert.That(await WaitForPrefetchDataAsync(consumer).WaitAsync(s_testTimeout)).IsFalse();

        // The published state is still pending here, as a held EOF can be. It must not complete
        // every later wait, or the consume loop would spin.
        Task<bool> nextWait = WaitForPrefetchDataAsync(consumer);
        await Assert.That(nextWait.IsCompleted).IsFalse();
        Invoke(consumer, "WakeForeground");
        await Assert.That(await nextWait.WaitAsync(s_testTimeout)).IsFalse();
    }

    [Test]
    public async Task RepeatedEof_DoesNotWakeAgain()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        Publish(consumer, Publication.PartitionEof);
        int version = GetWakeVersion(consumer);

        // An idle partition reports its end with every empty fetch.
        Publish(consumer, Publication.PartitionEof);

        await Assert.That(GetWakeVersion(consumer)).IsEqualTo(version);
    }

    private static KafkaConsumer<string, string> CreateConsumer()
    {
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                OffsetCommitMode = OffsetCommitMode.Manual,
                EnablePartitionEof = true,
                FetchMaxWaitMs = FetchMaxWaitMs
            },
            Serializers.String,
            Serializers.String);

        GetField("_initialized").SetValue(consumer, true);
        GetField("_prefetchEnabled").SetValue(consumer, true);
        consumer.Assign(s_partition);
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)GetField("_fetchPositions").GetValue(consumer)!;
        fetchPositions[s_partition] = 10;
        // Assign publishes its own changes. Start from a consume loop that has observed them.
        GetField("_observedForegroundWakeVersion").SetValue(consumer, GetWakeVersion(consumer));
        GetField("_observedPausedSnapshotVersion").SetValue(consumer, GetField("_pausedSnapshotVersion").GetValue(consumer));
        return consumer;
    }

    private static void Publish(KafkaConsumer<string, string> consumer, Publication publication)
    {
        object fetchBufferEpoch = GetField("_fetchBufferEpoch").GetValue(consumer)!;
        switch (publication)
        {
            case Publication.PartitionEof:
                Invoke(consumer, "TryQueuePartitionEof", s_partition, 10L, fetchBufferEpoch);
                break;
            case Publication.Revocation:
                Invoke(consumer, "QueueCoordinatorRevokedPartitionsForFetchClear", new List<TopicPartition> { s_partition }, null);
                break;
            case Publication.DivergingEpoch:
                Invoke(consumer, "StageDivergingEpochReset", s_partition, 5L, 1, fetchBufferEpoch, true);
                Invoke(consumer, "CompleteDivergingEpochResets");
                break;
            case Publication.StopFetching:
                ((IConsumerFetchControl)consumer).StopFetching();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(publication), publication, null);
        }
    }

    private static Task<bool> WaitForPrefetchDataAsync(KafkaConsumer<string, string> consumer)
    {
        return ((ValueTask<bool>)Invoke(consumer, "WaitForPrefetchDataAsync", CancellationToken.None)!).AsTask();
    }

    private static int GetWakeVersion(KafkaConsumer<string, string> consumer)
    {
        return (int)GetField("_foregroundWakeVersion").GetValue(consumer)!;
    }

    private static object? Invoke(KafkaConsumer<string, string> consumer, string name, params object?[] arguments)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(candidate => candidate.Name == name && candidate.GetParameters().Length == arguments.Length);
        return method.Invoke(consumer, arguments);
    }

    private static FieldInfo GetField(string name)
    {
        return typeof(KafkaConsumer<string, string>).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{name} field not found");
    }
}
