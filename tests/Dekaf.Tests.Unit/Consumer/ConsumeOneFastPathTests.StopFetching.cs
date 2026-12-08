using System.Diagnostics;
using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class ConsumeOneFastPathTests
{
    [Test]
    [Arguments(1)]
    [Arguments(100)]
    public async Task ConsumeOneAsync_AfterStopFetching_ReturnsBufferedRecordsThenNullWithoutWaiting(int queuedMinMessages)
    {
        var fetch = PendingFetchData.Create(Topic, Partition,
        [
            CreateBatch(20,
                CreateRecord(0, "a", "one"),
                CreateRecord(1, "b", "two"))
        ]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(
            loggerFactory: null, queuedMinMessages, fetchMaxWaitMs: 200, fetch);
        MarkManualAssignmentCurrent(consumer);

        ((IConsumerFetchControl)consumer).StopFetching();

        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? second = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        long started = Stopwatch.GetTimestamp();
        // No broker is reachable: a fetch attempt would use the whole timeout.
        ConsumeResult<string, string>? third = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));

        await Assert.That(first!.Value.Value).IsEqualTo("one");
        await Assert.That(second!.Value.Value).IsEqualTo("two");
        await Assert.That(third).IsNull();
        await Assert.That(Stopwatch.GetElapsedTime(started)).IsLessThan(TimeSpan.FromSeconds(15));
    }

    [Test]
    public async Task ConsumeOneAsync_AfterStopFetching_ReturnsQueuedEof()
    {
        var fetch = PendingFetchData.Create(Topic, Partition, [CreateBatch(20, CreateRecord(0, "a", "one"))]);
        await using KafkaConsumer<string, string> consumer = CreateInitializedConsumer(fetch);
        MarkManualAssignmentCurrent(consumer);
        ((IConsumerFetchControl)consumer).StopFetching();

        ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        GetPendingEofEvents(consumer).Enqueue((new TopicPartition(Topic, Partition), 21L));
        ConsumeResult<string, string>? eof = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));

        await Assert.That(record!.Value.Value).IsEqualTo("one");
        await Assert.That(eof!.Value.IsPartitionEof).IsTrue();
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30))).IsNull();
    }
}
