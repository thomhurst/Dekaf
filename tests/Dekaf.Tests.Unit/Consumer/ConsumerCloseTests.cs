using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Tests for consumer CloseAsync functionality.
/// </summary>
public class ConsumerCloseTests
{
    [Test]
    public async Task ConsumerCloseOptions_DefaultsToKafkaMembershipBehavior()
    {
        var options = new ConsumerCloseOptions();

        await Assert.That(options.GroupMembershipOperation)
            .IsEqualTo(ConsumerGroupMembershipOperation.Default);
    }

    [Test]
    public async Task KafkaConsumer_CloseAsync_RejectsInvalidMembershipOperation()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-consumer"
        };

        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);

        var closeOptions = new ConsumerCloseOptions
        {
            GroupMembershipOperation = (ConsumerGroupMembershipOperation)int.MaxValue
        };

        await Assert.That(async () => await consumer.CloseAsync(closeOptions))
            .Throws<ArgumentOutOfRangeException>();

        // Invalid options are rejected before the consumer transitions to closed.
        await consumer.CloseAsync();
    }

    #region Consumer CloseAsync Idempotency Tests

    [Test]
    public async Task KafkaConsumer_CloseAsync_IsIdempotent()
    {
        // Create a minimal consumer for testing
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-consumer"
            // Note: No GroupId, so no coordinator - tests basic close behavior
        };

        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);

        // First close should succeed
        await consumer.CloseAsync();

        // Second close should also succeed (idempotent)
        await consumer.CloseAsync();

        // If we got here without exceptions, the test passed
        // Verify consumer state reflects closed status
        IReadOnlySet<string> subscription = consumer.Subscription;
        await Assert.That(subscription.Count).IsEqualTo(0);
    }

    [Test]
    public async Task KafkaConsumer_CloseAsync_HandlesCancellation()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-consumer"
        };

        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);

        // Close with already-cancelled token should still work
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Should complete without throwing (graceful handling of cancellation)
        try
        {
            await consumer.CloseAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // This is acceptable - cancellation was respected
        }

        // Either graceful completion or caught cancellation is valid
        IReadOnlySet<string> subscription = consumer.Subscription;
        await Assert.That(subscription.Count).IsEqualTo(0);
    }

    [Test]
    public async Task KafkaConsumer_DisposeAsync_CallsCloseInternally()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-consumer"
        };

        var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);

        // Dispose should work without prior close
        await consumer.DisposeAsync();

        // Consumer should be disposed - calling close should do nothing (already closed)
        await consumer.CloseAsync();

        // If we got here without exceptions, the test passed
        IReadOnlySet<string> subscription = consumer.Subscription;
        await Assert.That(subscription.Count).IsEqualTo(0);
    }

    #endregion

    #region Use After Close Tests

    [Test]
    [MethodDataSource(nameof(CallsRejectedAfterClose))]
    public async Task AfterCloseAsync_CallThrowsObjectDisposedException(RejectedCall call)
    {
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer();
        consumer.Assign(s_partition);
        await consumer.CloseAsync();

        await Assert.That(async () => await call.Invoke(consumer)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task AfterDisposeAsync_CommitAndAssignThrowObjectDisposedException()
    {
        KafkaConsumer<string, string> consumer = CreateGroupConsumer();
        consumer.Assign(s_partition);
        await consumer.DisposeAsync();

        await Assert.That(async () => await consumer.CommitAsync()).Throws<ObjectDisposedException>();
        await Assert.That(() => consumer.Assign(s_partition)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task AfterCancelledCloseAsync_ReadThrowsAndCloseAndDisposeCanBeRepeated()
    {
        KafkaConsumer<string, string> consumer = CreateGroupConsumer();
        consumer.Assign(s_partition);

        await Assert.That(async () => await consumer.CloseAsync(new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();

        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1)))
            .Throws<ObjectDisposedException>();
        await consumer.CloseAsync();
        await consumer.DisposeAsync();
        await consumer.DisposeAsync();
        await consumer.CloseAsync();
    }

    private static readonly TopicPartition s_partition = new("topic-a", 0);

    public sealed record RejectedCall(string Name, Func<IKafkaConsumer<string, string>, ValueTask> Invoke)
    {
        public override string ToString()
        {
            return Name;
        }
    }

    public static IEnumerable<Func<RejectedCall>> CallsRejectedAfterClose()
    {
        yield return () => new("ConsumeOneAsync", static async c => await c.ConsumeOneAsync(TimeSpan.FromSeconds(1)));
        yield return () => new("ConsumeOneAsync without waiting", static async c => await c.ConsumeOneAsync(TimeSpan.Zero));
        yield return () => new("ConsumeAsync", static c => ReadFirstAsync(c.ConsumeAsync()));
        yield return () => new("ConsumeAsync in batches", static c => ReadFirstAsync(c.ConsumeAsync().Batch(2)));
        yield return () => new("ConsumeBatchAsync", static c => ReadFirstAsync(c.ConsumeBatchAsync()));
        yield return () => new("ConsumeRawBatchAsync", static c => ReadFirstAsync(c.ConsumeRawBatchAsync()));
        yield return () => new("ConsumeSnapshotAsync", static c => ReadFirstAsync(c.ConsumeSnapshotAsync()));
        yield return () => new("InitializeAsync", static c => c.InitializeAsync());
        yield return () => new("Subscribe", static c => Run(() => c.Subscribe("topic-a")));
        yield return () => new("Subscribe with a filter", static c => Run(() => c.Subscribe(static _ => true)));
        yield return () => new("SubscribePattern", static c => Run(() => c.SubscribePattern("topic-.*")));
        yield return () => new("Unsubscribe", static c => Run(c.Unsubscribe));
        yield return () => new("Assign", static c => Run(() => c.Partitions.Assign(s_partition)));
        yield return () => new("Unassign", static c => Run(c.Partitions.Unassign));
        yield return () => new(
            "IncrementalAssign",
            static c => Run(() => c.Partitions.IncrementalAssign([new TopicPartitionOffset("topic-a", 0, 1)])));
        yield return () => new("IncrementalUnassign", static c => Run(() => c.Partitions.IncrementalUnassign([s_partition])));
        yield return () => new("CommitAsync", static c => c.CommitAsync());
        yield return () => new("CommitAsync with offsets", static c => c.CommitAsync([new TopicPartitionOffset("topic-a", 0, 1)]));
        yield return () => new(
            "GetCommittedOffsetAsync",
            static async c => await c.Positions.GetCommittedOffsetAsync(s_partition));
        yield return () => new(
            "GetCommittedOffsetsAsync",
            static async c => await ((KafkaConsumer<string, string>)c).GetCommittedOffsetsAsync([s_partition]));
        yield return () => new(
            "SeekToTailAsync",
            static async c => await ((KafkaConsumer<string, string>)c).SeekToTailAsync(s_partition, 1));
        yield return () => new("GetCurrentLag", static c => Run(() => ((KafkaConsumer<string, string>)c).GetCurrentLag(s_partition)));
        yield return () => new(
            "QueryCurrentLagAsync",
            static async c => await ((KafkaConsumer<string, string>)c).QueryCurrentLagAsync(s_partition));
        yield return () => new(
            "QueryWatermarkOffsetsAsync",
            static async c => await c.Offsets.QueryWatermarkOffsetsAsync(s_partition));
        yield return () => new(
            "GetOffsetsForTimesAsync",
            static async c => await c.Offsets.GetOffsetsForTimesAsync([new TopicPartitionTimestamp("topic-a", 0, 1)]));
    }

    private static ValueTask Run(Action action)
    {
        action();
        return ValueTask.CompletedTask;
    }

    private static async ValueTask ReadFirstAsync<T>(IAsyncEnumerable<T> stream)
    {
        await using IAsyncEnumerator<T> enumerator = stream.GetAsyncEnumerator();
        await enumerator.MoveNextAsync();
    }

    private static KafkaConsumer<string, string> CreateGroupConsumer()
    {
        return new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "group-a",
                OffsetCommitMode = OffsetCommitMode.Manual
            },
            Serializers.String,
            Serializers.String);
    }

    #endregion
}
