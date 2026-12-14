using System.Reflection;
using Dekaf.Consumer;

namespace Dekaf.Tests.Integration;

internal static class ConsumerInternals
{
    /// <summary>
    /// The partitions <paramref name="consumer"/>'s group coordinator owns now. The consumer's own
    /// <see cref="IKafkaConsumer{TKey, TValue}.Assignment"/> follows in its next read, which
    /// delivers the matching rebalance callback; a loss empties this at once.
    /// </summary>
    public static IReadOnlyCollection<TopicPartition> CoordinatorAssignment<TKey, TValue>(IKafkaConsumer<TKey, TValue> consumer)
    {
        return Coordinator(consumer).Assignment;
    }

    public static ConsumerCoordinator Coordinator<TKey, TValue>(IKafkaConsumer<TKey, TValue> consumer)
    {
        var coordinator = (ConsumerCoordinator?)typeof(KafkaConsumer<TKey, TValue>)
            .GetField("_coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue((KafkaConsumer<TKey, TValue>)consumer);
        return coordinator ?? throw new InvalidOperationException("The consumer has no group coordinator.");
    }
}
